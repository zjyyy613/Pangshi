using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Drawing.Color;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace WTG0.SelectionProbe.Core;

internal sealed record OcrRaster(int Width, int Height, byte[] Pixels)
{
    public static OcrRaster FromImage(BitmapSource image, int maxDimension)
    {
        double scale = Math.Min(1, maxDimension / (double)Math.Max(image.PixelWidth, image.PixelHeight));
        if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var raster = new OcrRaster(converted.PixelWidth, converted.PixelHeight, new byte[converted.PixelWidth * converted.PixelHeight * 4]);
        converted.CopyPixels(raster.Pixels, raster.Width * 4, 0);
        for (int i = 0; i < raster.Pixels.Length; i += 4)
        {
            int alpha = raster.Pixels[i + 3];
            if (alpha == 255) continue;
            for (int channel = 0; channel < 3; channel++)
                raster.Pixels[i + channel] = (byte)((raster.Pixels[i + channel] * alpha + 255 * (255 - alpha)) / 255);
            raster.Pixels[i + 3] = 255;
        }
        return raster;
    }

    public OcrRaster EnlargeIfSmall(int maxDimension)
    {
        const int padding = 12;
        if (Math.Min(Width, Height) >= 80) return this;
        double factor = Math.Min(2, (maxDimension - 2.0 * padding) / Math.Max(Width, Height));
        if (factor <= 0) return this;
        int innerWidth = Math.Max(1, (int)Math.Floor(Width * factor));
        int innerHeight = Math.Max(1, (int)Math.Floor(Height * factor));
        using var source = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        Transfer(source, Pixels, read: false);
        using var target = new Bitmap(innerWidth + padding * 2, innerHeight + padding * 2, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(target))
        {
            int shade = BorderGray();
            graphics.Clear(Color.FromArgb(shade, shade, shade));
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(source, new Rectangle(padding, padding, innerWidth, innerHeight), 0, 0, Width, Height,
                GraphicsUnit.Pixel, attributes);
        }
        var pixels = new byte[target.Width * target.Height * 4];
        Transfer(target, pixels, read: true);
        return new OcrRaster(target.Width, target.Height, pixels);
    }

    public OcrRaster StretchContrast(out bool inverted)
    {
        inverted = BorderGray() < 128;
        var output = new byte[Pixels.Length];
        int low = 255;
        int high = 0;
        for (int i = 0; i < Pixels.Length; i += 4)
        {
            byte value = GrayAt(i);
            low = Math.Min(low, value);
            high = Math.Max(high, value);
            output[i] = value;
        }
        int range = Math.Max(1, high - low);
        for (int i = 0; i < output.Length; i += 4)
        {
            int value = high == low ? output[i] : (output[i] - low) * 255 / range;
            if (inverted) value = 255 - value;
            output[i] = output[i + 1] = output[i + 2] = (byte)value;
            output[i + 3] = 255;
        }
        return new OcrRaster(Width, Height, output);
    }

    private int BorderGray()
    {
        int[] corners = [GrayAt(0), GrayAt((Width - 1) * 4), GrayAt((Height - 1) * Width * 4), GrayAt(Pixels.Length - 4)];
        Array.Sort(corners);
        return (corners[1] + corners[2]) / 2;
    }

    private byte GrayAt(int offset) =>
        (byte)((Pixels[offset] * 11 + Pixels[offset + 1] * 59 + Pixels[offset + 2] * 30) / 100);

    private static void Transfer(Bitmap bitmap, byte[] pixels, bool read)
    {
        int rowBytes = bitmap.Width * 4;
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            read ? ImageLockMode.ReadOnly : ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int row = 0; row < bitmap.Height; row++)
            {
                IntPtr address = data.Scan0 + row * data.Stride;
                if (read) Marshal.Copy(address, pixels, row * rowBytes, rowBytes);
                else Marshal.Copy(pixels, row * rowBytes, address, rowBytes);
            }
        }
        finally { bitmap.UnlockBits(data); }
        if (read)
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
    }
}
