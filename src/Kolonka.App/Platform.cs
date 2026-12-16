using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Kolonka.AppCore.Services;
using Microsoft.Win32;

namespace Kolonka.App;

internal static class Native
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr handle);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2;
    private const uint SWP_NOSIZE = 1, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10;

    public static void StyleWindow(Window w, bool dark)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        int round = DWMWCP_ROUND, d = dark ? 1 : 0;
        DwmSetWindowAttribute(h, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref d, sizeof(int));
    }

    public static void MoveTo(Window w, int xPx, int yPx)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        SetWindowPos(h, IntPtr.Zero, xPx, yPx, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

/// <summary>Windows light/dark mode (apps and taskbar) and the matching WPF resource dictionary.</summary>
internal static class ThemeManager
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool AppsUseDark => !ReadLight("AppsUseLightTheme");
    public static bool TaskbarUsesDark => !ReadLight("SystemUsesLightTheme");

    private static bool ReadLight(string name)
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(name) is not int i || i != 0; }
        catch { return true; }
    }

    public static void Apply(Application app)
    {
        var uri = new Uri(AppsUseDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative);
        app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = uri };
        foreach (Window w in app.Windows) Native.StyleWindow(w, AppsUseDark);
    }
}

/// <summary>Marshals view-model callbacks onto the WPF dispatcher.</summary>
internal sealed class WpfDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null) return;
        if (d.CheckAccess()) action(); else d.BeginInvoke(action);
    }
}
