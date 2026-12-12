using System.Windows;
using Koda.Core.Config;
using Application = System.Windows.Application;

namespace Koda.App.Services;

public static class ThemeManager
{
    private static readonly Uri DarkUri = new("Theme/PaletteDark.xaml", UriKind.Relative);
    private static readonly Uri LightUri = new("Theme/PaletteLight.xaml", UriKind.Relative);

    public static AppThemeMode CurrentTheme { get; private set; } = AppThemeMode.Dark;

    public static event Action<AppThemeMode>? ThemeChanged;

    public static void Apply(AppThemeMode mode)
    {
        var app = Application.Current;
        if (app == null)
        {
            CurrentTheme = mode;
            return;
        }

        var next = new ResourceDictionary { Source = mode == AppThemeMode.Light ? LightUri : DarkUri };

        var merged = app.Resources.MergedDictionaries;
        ResourceDictionary? existingPalette = null;
        int paletteIndex = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            string src = merged[i].Source?.OriginalString ?? string.Empty;
            if (src.Contains("PaletteDark.xaml", StringComparison.OrdinalIgnoreCase) ||
                src.Contains("PaletteLight.xaml", StringComparison.OrdinalIgnoreCase))
            {
                existingPalette = merged[i];
                paletteIndex = i;
                break;
            }
        }

        if (paletteIndex >= 0 && existingPalette != null)
        {
            merged[paletteIndex] = next;
        }
        else
        {
            merged.Insert(0, next);
        }

        CurrentTheme = mode;
        ThemeChanged?.Invoke(mode);
    }
}
