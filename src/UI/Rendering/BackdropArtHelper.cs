using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AetherMC.UI.Rendering;

/// <summary>
/// Loads embedded theme wallpapers cleanly and generates an ultra-lightweight (~60 KB)
/// pre-blurred ambient backdrop for frosted-glass sub-pages with 0% ongoing GPU blur cost.
/// </summary>
public static class BackdropArtHelper
{
    public static BitmapSource? LoadResourceBitmap(string resourceRelativePath, int decodeWidth = 1440)
    {
        try
        {
            var uri = new Uri($"pack://application:,,,/{resourceRelativePath.TrimStart('/')}", UriKind.Absolute);
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo == null) return null;
            using var s = streamInfo.Stream;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = s;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public static BitmapSource? LoadFileBitmap(string filePath, int decodeWidth = 1440)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.DecodePixelWidth = decodeWidth;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>
    /// Creates a soft, smooth frosted-glass ambient blur of any wallpaper at 144x90 resolution (<55 KB RAM).
    /// Rendered once per theme switch -> silky smooth frosted depth across all sub-pages with zero frame overhead!
    /// </summary>
    public static BitmapSource CreateSoftBlurredBackdrop(BitmapSource source)
    {
        const int w = 144;
        const int h = 90;

        var scaled = new TransformedBitmap(source, new ScaleTransform(w / (double)source.PixelWidth, h / (double)source.PixelHeight));
        var fmt = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        int actualW = fmt.PixelWidth;
        int actualH = fmt.PixelHeight;
        var src = new byte[actualW * actualH * 4];
        fmt.CopyPixels(src, actualW * 4, 0);

        var tmp = new byte[src.Length];
        // 3-pass separable box blur (radius 4) approximates a lush Gaussian blur cleanly
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurH(src, tmp, actualW, actualH, 4);
            BoxBlurV(tmp, src, actualW, actualH, 4);
        }

        var result = BitmapSource.Create(actualW, actualH, 96, 96, PixelFormats.Bgra32, null, src, actualW * 4);
        result.Freeze();
        return result;
    }

    private static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        int diam = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int sb = 0, sg = 0, sr = 0;
                for (int k = -r; k <= r; k++)
                {
                    int sx = Math.Clamp(x + k, 0, w - 1);
                    int idx = (row + sx) * 4;
                    sb += src[idx]; sg += src[idx + 1]; sr += src[idx + 2];
                }
                int o = (row + x) * 4;
                dst[o] = (byte)(sb / diam);
                dst[o + 1] = (byte)(sg / diam);
                dst[o + 2] = (byte)(sr / diam);
                dst[o + 3] = 255;
            }
        }
    }

    private static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        int diam = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sb = 0, sg = 0, sr = 0;
                for (int k = -r; k <= r; k++)
                {
                    int sy = Math.Clamp(y + k, 0, h - 1);
                    int idx = (sy * w + x) * 4;
                    sb += src[idx]; sg += src[idx + 1]; sr += src[idx + 2];
                }
                int o = (y * w + x) * 4;
                dst[o] = (byte)(sb / diam);
                dst[o + 1] = (byte)(sg / diam);
                dst[o + 2] = (byte)(sr / diam);
                dst[o + 3] = 255;
            }
        }
    }
}
