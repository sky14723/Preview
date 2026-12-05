using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;

namespace Preview;

public enum AppThemeChoice { System, Light, Dark }

/// <summary>Window look: Mica background (Windows 11) and the light/dark choice, remembered per user.</summary>
internal static class Appearance
{
    private const string Key = @"Software\Preview\Appearance";
    private static readonly List<WeakReference<Window>> s_windows = [];

    public static AppThemeChoice Theme
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return key?.GetValue("Theme") is string s && Enum.TryParse(s, out AppThemeChoice t) ? t : AppThemeChoice.System;
            }
            catch
            {
                return AppThemeChoice.System;
            }
        }
    }

    /// <summary>Mica behind the window where Windows supports it (11); otherwise the plain theme background stays.</summary>
    public static bool UseMica(Window window)
    {
        try
        {
            if (!MicaController.IsSupported()) return false;
            window.SystemBackdrop = new MicaBackdrop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Register(Window window)
    {
        lock (s_windows) s_windows.Add(new WeakReference<Window>(window));
        Apply(window, Theme);
    }

    public static void SetTheme(AppThemeChoice theme)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            key.SetValue("Theme", theme.ToString());
        }
        catch
        {
        }

        lock (s_windows)
        {
            foreach (var w in s_windows.ToList())
            {
                if (w.TryGetTarget(out var window)) Apply(window, theme);
                else s_windows.Remove(w);
            }
        }
    }

    private static void Apply(Window window, AppThemeChoice theme)
    {
        if (window.Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                AppThemeChoice.Light => ElementTheme.Light,
                AppThemeChoice.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        try
        {
            window.AppWindow.TitleBar.PreferredTheme = theme switch
            {
                AppThemeChoice.Light => TitleBarTheme.Light,
                AppThemeChoice.Dark => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode,
            };
        }
        catch
        {
        }
    }
}
