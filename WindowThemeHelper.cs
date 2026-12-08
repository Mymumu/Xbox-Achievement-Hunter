using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace XboxAchievementHunter;

internal static class WindowThemeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyTitleBarTheme(Window window, bool isDark)
    {
        if (window.IsLoaded)
        {
            ApplyNow(window, isDark);
        }
        else
        {
            window.SourceInitialized += (_, _) => ApplyNow(window, isDark);
        }
    }

    public static void ApplyDarkTitleBar(Window window) => ApplyTitleBarTheme(window, isDark: true);

    private static void ApplyNow(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int useDark = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));

            // COLORREF is 0x00BBGGRR
            // Dark:  #0B100E => 0x000E100B
            // Light: #F3F6F4 => 0x00F4F6F3
            int captionColor = isDark ? 0x000E100B : 0x00F4F6F3;
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
        }
        catch
        {
            // Best-effort on older Windows versions.
        }
    }
}
