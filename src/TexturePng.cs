using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ViceViewerVI;

// RGBA8 pixels to a WPF bitmap and to PNG.
public static class TexturePng
{
    public static BitmapSource Bitmap(byte[] rgba, int w, int h, bool alpha = true)
    {
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = alpha ? rgba[i + 3] : (byte)255;
        }
        var b = BitmapSource.Create(w, h, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, bgra, w * 4);
        b.Freeze();
        return b;
    }

    public static void Save(byte[] rgba, int w, int h, string path)
    {
        using var f = File.Create(path);
        Encode(rgba, w, h, f);
    }

    public static void Encode(byte[] rgba, int w, int h, Stream s)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(Bitmap(rgba, w, h)));
        enc.Save(s);
    }
}
