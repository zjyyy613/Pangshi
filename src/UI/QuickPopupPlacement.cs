using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace WTG0.SelectionProbe.UI;

public static class QuickPopupPlacement
{
    public static Point Find(Rect workArea, Rect anchor, Point pointer, Size popup, double gap)
    {
        double maxX = Math.Max(workArea.Left, workArea.Right - popup.Width);
        double maxY = Math.Max(workArea.Top, workArea.Bottom - popup.Height);
        Point Clamp(double x, double y) => new(Math.Clamp(x, workArea.Left, maxX), Math.Clamp(y, workArea.Top, maxY));
        var choices = new[]
        {
            Clamp(anchor.Right + gap, anchor.Top - gap),
            Clamp(anchor.Left - popup.Width - gap, anchor.Top - gap),
            Clamp(pointer.X, anchor.Bottom + gap),
            Clamp(pointer.X, anchor.Top - popup.Height - gap)
        };
        Point best = choices[0];
        double overlap = double.PositiveInfinity;
        foreach (var location in choices)
        {
            var visible = Rect.Intersect(new Rect(location, popup), anchor);
            double area = visible.IsEmpty ? 0 : visible.Width * visible.Height;
            if (area == 0) return location;
            if (area < overlap)
            {
                overlap = area;
                best = location;
            }
        }
        return best;
    }

    internal static void Move(FrameworkElement surface, Rect? selection, System.Drawing.Point mouse)
    {
        if (PresentationSource.FromVisual(surface) is not HwndSource host ||
            !GetWindowRect(host.Handle, out var window) || window.Right <= window.Left || window.Bottom <= window.Top) return;
        var area = System.Windows.Forms.Screen.FromPoint(mouse).WorkingArea;
        if (host.CompositionTarget is { } target)
        {
            var fromPixels = target.TransformFromDevice;
            var margin = surface.Margin;
            surface.MaxWidth = Math.Max(1, Math.Floor(area.Width * fromPixels.M11 - margin.Left - margin.Right));
            surface.MaxHeight = Math.Min(430, Math.Max(1, Math.Floor(area.Height * fromPixels.M22 - margin.Top - margin.Bottom)));
        }
        var work = new Rect(area.Left, area.Top, area.Width, area.Height);
        var mouseArea = new Rect(mouse.X - 30, mouse.Y - 12, 60, 24);
        var anchor = selection is Rect selected ? Rect.Intersect(work, selected) : mouseArea;
        if (anchor.IsEmpty || anchor.Width <= 0 || anchor.Height <= 0) anchor = mouseArea;
        var size = new Size(window.Right - window.Left, window.Bottom - window.Top);
        var location = Find(work, anchor, new Point(mouse.X, mouse.Y), size, 10);
        if (window.Left == (int)location.X && window.Top == (int)location.Y) return;
        SetWindowPos(host.Handle, IntPtr.Zero, (int)location.X, (int)location.Y, 0, 0, 0x0015);
    }

    internal static void DockRightEdge(FrameworkElement surface, System.Drawing.Point mouse)
    {
        if (PresentationSource.FromVisual(surface) is not HwndSource host ||
            !GetWindowRect(host.Handle, out var window) || window.Right <= window.Left || window.Bottom <= window.Top) return;
        var area = System.Windows.Forms.Screen.FromPoint(mouse).WorkingArea;
        int width = window.Right - window.Left;
        int height = window.Bottom - window.Top;
        int x = area.Right - width;
        int y = Math.Clamp(window.Top, area.Top + 48, Math.Max(area.Top + 48, area.Bottom - height - 48));
        if (window.Left == x && window.Top == y) return;
        SetWindowPos(host.Handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
