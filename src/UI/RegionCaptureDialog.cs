using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WTG0.SelectionProbe.Core;
using Color = System.Drawing.Color;
using Pen = System.Drawing.Pen;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Forms = System.Windows.Forms;

namespace WTG0.SelectionProbe.UI;

public sealed class RegionCaptureDialog : Forms.Form
{
    private readonly Bitmap _snapshot;
    private readonly Rectangle _monitor;
    private Point? _start;
    private Rectangle _selection;

    private RegionCaptureDialog(Rectangle monitor, Bitmap snapshot)
    {
        _snapshot = snapshot;
        _monitor = monitor;
        AutoScaleMode = Forms.AutoScaleMode.None;
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Forms.Cursors.Cross;
        Text = "框选截图 · Esc 取消";
        Bounds = monitor;
    }

    public static async Task<BitmapSource?> CaptureRegionAsync()
    {
        Rectangle monitor = Forms.Screen.FromPoint(Forms.Control.MousePosition).Bounds;
        DwmFlush();
        using var snapshot = CapturePixels(monitor);
        using var dialog = new RegionCaptureDialog(monitor, snapshot);
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return null;
        var region = dialog._selection;
        // Wait for the desktop compositor to remove the selection overlay before reading physical pixels.
        await Task.Delay(50);
        DwmFlush();
        using var captured = CapturePixels(region);
        OcrDiagnostics.Write($"capture screen_px={region.X},{region.Y},{region.Width},{region.Height} dpi={dialog.DeviceDpi} image_px={captured.Width}x{captured.Height}");
        return ToOpaqueSource(captured);
    }

    private static Bitmap CapturePixels(Rectangle bounds)
    {
        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public static Rectangle GetSelection(Point start, Point end, Rectangle bounds) =>
        Rectangle.Intersect(bounds, Rectangle.FromLTRB(
            Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)));

    public static BitmapSource Crop(Bitmap snapshot, Rectangle region)
    {
        using var cropped = snapshot.Clone(region, PixelFormat.Format32bppRgb);
        return ToOpaqueSource(cropped);
    }

    private static BitmapSource ToOpaqueSource(Bitmap bitmap)
    {
        int stride = bitmap.Width * 4;
        var pixels = new byte[stride * bitmap.Height];
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int row = 0; row < bitmap.Height; row++)
                Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * stride, stride);
        }
        finally { bitmap.UnlockBits(data); }
        // The fourth byte in GDI's 32-bit RGB surface is unused. Give WPF BGR pixels, not alpha.
        var image = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
        image.Freeze();
        return image;
    }

    protected override void OnPaint(Forms.PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(_snapshot, 0, 0);
        using var dim = new SolidBrush(Color.FromArgb(112, 12, 23, 18));
        e.Graphics.FillRectangle(dim, ClientRectangle);
        if (_selection.Width > 0 && _selection.Height > 0)
        {
            var client = new Rectangle(PointToClient(_selection.Location), _selection.Size);
            var source = new Rectangle(_selection.X - _monitor.X, _selection.Y - _monitor.Y, _selection.Width, _selection.Height);
            e.Graphics.DrawImage(_snapshot, client, source, GraphicsUnit.Pixel);
            using var pen = new Pen(Color.FromArgb(171, 233, 196), 2);
            e.Graphics.DrawRectangle(pen, client);
        }
        else if (_start is null)
        {
            using var font = new Font("Microsoft YaHei UI", 11);
            const string hint = "拖动框选文字区域   ·   Esc 取消";
            var size = Forms.TextRenderer.MeasureText(hint, font);
            var box = new Rectangle((ClientSize.Width - size.Width) / 2 - 12, 18, size.Width + 24, size.Height + 16);
            using var background = new SolidBrush(Color.FromArgb(24, 54, 43));
            e.Graphics.FillRectangle(background, box);
            Forms.TextRenderer.DrawText(e.Graphics, hint, font, box, Color.White,
                Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.SingleLine);
        }
    }

    protected override void OnMouseDown(Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Right) DialogResult = Forms.DialogResult.Cancel;
        if (e.Button != Forms.MouseButtons.Left) return;
        _start = PointToScreen(e.Location);
        _selection = Rectangle.Empty;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(Forms.MouseEventArgs e)
    {
        if (_start is not { } start) return;
        var next = GetSelection(start, PointToScreen(e.Location), _monitor);
        if (next == _selection) return;
        var redraw = _selection.IsEmpty ? next : Rectangle.Union(_selection, next);
        _selection = next;
        redraw.Inflate(3, 3);
        Invalidate(new Rectangle(PointToClient(redraw.Location), redraw.Size));
    }

    protected override void OnMouseUp(Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left || _start is not { } start) return;
        _selection = GetSelection(start, PointToScreen(e.Location), _monitor);
        _start = null;
        Capture = false;
        if (_selection.Width >= 4 && _selection.Height >= 4)
        {
            DialogResult = Forms.DialogResult.OK;
            Opacity = 0;
            Hide();
        }
        else Invalidate();
    }

    protected override bool ProcessCmdKey(ref Forms.Message msg, Forms.Keys keyData)
    {
        if (keyData != Forms.Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
        DialogResult = Forms.DialogResult.Cancel;
        return true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (Visible && DialogResult == Forms.DialogResult.None) DialogResult = Forms.DialogResult.Cancel;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

}
