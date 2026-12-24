using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AIBlogGarden.Models;
using Microsoft.Win32;

namespace AIBlogGarden.Infrastructure;

/// <summary>
/// Manages live Light / Dark / System theme switching via DynamicResource palette swapping,
/// Windows titlebar DWM dark-mode synchronization, and OS UserPreferenceChanged tracking.
/// </summary>
public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private static readonly Uri LightPaletteUri = new("Themes/LightColors.xaml", UriKind.Relative);
    private static readonly Uri DarkPaletteUri = new("Themes/DarkColors.xaml", UriKind.Relative);

    private static AppThemeMode _currentMode = AppThemeMode.System;
    private static bool _isSystemHooked;

    public static bool IsDarkActive { get; private set; }
    public static AppThemeMode CurrentMode => _currentMode;
    public static event EventHandler<bool>? ThemeChanged;

    public static bool ResolveIsDark(AppThemeMode mode, Func<bool>? systemDarkDetector = null) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => (systemDarkDetector ?? IsWindowsSystemDarkMode)()
    };

    public static bool IsWindowsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // Fallback to Light mode if registry read is unavailable
        }
        return false;
    }

    public static void ApplyTheme(AppThemeMode mode, Window? window = null)
    {
        _currentMode = mode;
        var isDark = ResolveIsDark(mode);
        IsDarkActive = isDark;

        var app = Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            var targetUri = isDark ? DarkPaletteUri : LightPaletteUri;
            var newPalette = new ResourceDictionary { Source = targetUri };

            var existingIndex = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString ?? string.Empty;
                if (src.EndsWith("LightColors.xaml", StringComparison.OrdinalIgnoreCase) ||
                    src.EndsWith("DarkColors.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                merged[existingIndex] = newPalette;
            }
            else
            {
                merged.Insert(0, newPalette);
            }
        }

        if (window is not null)
        {
            ApplyWindowTitleBarTheme(window, isDark);
        }
        else if (app?.MainWindow is { } mainWindow)
        {
            ApplyWindowTitleBarTheme(mainWindow, isDark);
        }

        EnsureSystemThemeHook();
        ThemeChanged?.Invoke(null, isDark);
    }

    public static void ApplyWindowTitleBarTheme(Window window, bool isDark)
    {
        void SetAttribute()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int useDark = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref useDark, sizeof(int));
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            SetAttribute();
        }
        else
        {
            window.SourceInitialized += (_, _) => SetAttribute();
        }
    }

    private static void EnsureSystemThemeHook()
    {
        if (_isSystemHooked)
        {
            return;
        }

        _isSystemHooked = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || _currentMode != AppThemeMode.System)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (_currentMode == AppThemeMode.System)
            {
                ApplyTheme(AppThemeMode.System);
            }
        });
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
