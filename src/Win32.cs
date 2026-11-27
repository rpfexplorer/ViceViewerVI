using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ViceViewerVI;

// The Windows title bar in the app's dark colours (DWM; Windows 10 20H1+ for dark mode, Windows 11 for the colour).
public static class DarkTitleBar
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        int on = 1;
        DwmSetWindowAttribute(h, 20, ref on, 4);          // DWMWA_USE_IMMERSIVE_DARK_MODE
        int caption = 0x00211B18;                         // COLORREF 0x00BBGGRR of #181B21, the header's background
        DwmSetWindowAttribute(h, 35, ref caption, 4);     // DWMWA_CAPTION_COLOR (Windows 11; ignored before)
        int text = 0x00EEE9E6;                            // #E6E9EE
        DwmSetWindowAttribute(h, 36, ref text, 4);        // DWMWA_TEXT_COLOR
    }
}
