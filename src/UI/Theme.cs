using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace SideLoad.UI;

/// <summary>
/// Light/dark palettes that follow the Windows app theme (also while running) and the Windows 11 Mica backdrop.
/// Colours are swapped in Application.Resources, so every DynamicResource reference updates live.
/// </summary>
public static class Theme
{
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    /// <summary>Forced theme for screenshots/tests: "light" or "dark"; null = follow Windows.</summary>
    public static string? Override { get; set; }

    public static void Init()
    {
        Apply(DetectDark());
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    var dark = DetectDark();
                    if (dark != IsDark) Apply(dark);
                });
        };
    }

    private static bool DetectDark()
    {
        if (Override == "dark") return true;
        if (Override == "light") return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return true; }
    }

    public static void Apply(bool dark)
    {
        IsDark = dark;
        var r = Application.Current.Resources;
        var p = dark ? Dark : Light;
        foreach (var (key, color) in p)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            r[key] = brush;
            r[key + "Color"] = color;
        }
        foreach (Window w in Application.Current.Windows) ApplyBackdrop(w);
        Changed?.Invoke();
    }

    // Apple system colours (iOS/macOS), adapted to translucent layers over Mica.
    private static readonly (string, Color)[] Dark =
    {
        ("WindowBg", C("#1E1E20")),        // solid fallback when Mica is unavailable
        ("ContentBg", C("#D9161618")),     // content area over Mica: mostly opaque, faint tint
        ("SidebarBg", C("#26000000")),     // sidebar: Mica shows through
        ("Panel", C("#1C1C1E")),           // solid dialogs
        ("Card", C("#12FFFFFF")),
        ("CardHover", C("#1CFFFFFF")),
        ("CardPressed", C("#0CFFFFFF")),
        ("CardStroke", C("#14FFFFFF")),
        ("Field", C("#0FFFFFFF")),
        ("FieldStroke", C("#1FFFFFFF")),
        ("FieldFocus", C("#0A84FF")),
        ("NavSelected", C("#1AFFFFFF")),
        ("Divider", C("#14FFFFFF")),
        ("Text", C("#F5F5F7")),
        ("Muted", C("#98989F")),
        ("Faint", C("#636366")),
        ("Accent", C("#0A84FF")),
        ("AccentHover", C("#409CFF")),
        ("AccentSoft", C("#260A84FF")),
        ("OnAccent", C("#FFFFFF")),
        ("Good", C("#30D158")),
        ("Warn", C("#FFD60A")),
        ("Bad", C("#FF453A")),
        ("BadSoft", C("#24FF453A")),
        ("Toast", C("#F22C2C2E")),
        ("Flyout", C("#FC1F1F22")),
        ("Shadow", C("#000000")),
        ("IconTileA", C("#2C3650")),
        ("IconTileB", C("#3B2F57")),
    };

    private static readonly (string, Color)[] Light =
    {
        ("WindowBg", C("#F5F5F7")),
        ("ContentBg", C("#E6FBFBFD")),
        ("SidebarBg", C("#14FFFFFF")),
        ("Panel", C("#F5F5F7")),
        ("Card", C("#FFFFFF")),
        ("CardHover", C("#F9F9FB")),
        ("CardPressed", C("#F0F0F3")),
        ("CardStroke", C("#12000000")),
        ("Field", C("#FFFFFF")),
        ("FieldStroke", C("#1F000000")),
        ("FieldFocus", C("#007AFF")),
        ("NavSelected", C("#14000000")),
        ("Divider", C("#12000000")),
        ("Text", C("#1D1D1F")),
        ("Muted", C("#6E6E73")),
        ("Faint", C("#AEAEB2")),
        ("Accent", C("#007AFF")),
        ("AccentHover", C("#3395FF")),
        ("AccentSoft", C("#1A007AFF")),
        ("OnAccent", C("#FFFFFF")),
        ("Good", C("#248A3D")),
        ("Warn", C("#B25000")),
        ("Bad", C("#D70015")),
        ("BadSoft", C("#14FF3B30")),
        ("Toast", C("#F7FFFFFF")),
        ("Flyout", C("#FCF4F4F7")),
        ("Shadow", C("#4D000000")),
        ("IconTileA", C("#DCE6FF")),
        ("IconTileB", C("#E9DDFF")),
    };

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    // ---------------- Mica ----------------

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    /// <summary>True when the window got a Mica backdrop (Windows 11 22H2+); otherwise a solid background is used.</summary>
    public static bool ApplyBackdrop(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        bool mica = Environment.OSVersion.Version.Build >= 22621 && !SystemParameters.HighContrast && !ReducedTransparency();
        if (mica)
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
            int type = DWMSBT_MAINWINDOW;
            mica = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int)) == 0;
        }
        window.SetResourceReference(Window.BackgroundProperty, mica ? "TransparentBrush" : "WindowBg");
        return mica;
    }

    /// <summary>Windows "Transparency effects" switch (Settings → Personalisation → Colours).</summary>
    private static bool ReducedTransparency()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("EnableTransparency") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>Windows "Animation effects" switch; when off, motion is replaced by short cross-fades.</summary>
    public static bool ReduceMotion => !SystemParameters.ClientAreaAnimation;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
}
