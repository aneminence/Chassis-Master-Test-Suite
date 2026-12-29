using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Themes;

public enum AppThemeMode
{
    Dark,
    Light,
    IconGold,
    Glass,
    Custom
}

/// <summary>
/// Swaps the theme ResourceDictionary at Application.Resources.MergedDictionaries[0].
/// Custom mode starts from Dark and overrides brush colors from <see cref="CustomThemeColors"/>.
/// </summary>
public static class ThemeManager
{
    public const string DarkUri = "pack://application:,,,/Themes/Theme.Dark.xaml";
    public const string LightUri = "pack://application:,,,/Themes/Theme.Light.xaml";
    public const string IconGoldUri = "pack://application:,,,/Themes/Theme.IconGold.xaml";
    public const string GlassUri = "pack://application:,,,/Themes/Theme.Glass.xaml";

    public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.Dark;

    public static event EventHandler? ThemeChanged;

    public static AppThemeMode ParseMode(string? mode)
    {
        if (string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase))
            return AppThemeMode.Light;
        if (string.Equals(mode, "IconGold", StringComparison.OrdinalIgnoreCase))
            return AppThemeMode.IconGold;
        if (string.Equals(mode, "Glass", StringComparison.OrdinalIgnoreCase))
            return AppThemeMode.Glass;
        if (string.Equals(mode, "Custom", StringComparison.OrdinalIgnoreCase))
            return AppThemeMode.Custom;
        return AppThemeMode.Dark;
    }

    public static string ToStorage(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => "Light",
        AppThemeMode.IconGold => "IconGold",
        AppThemeMode.Glass => "Glass",
        AppThemeMode.Custom => "Custom",
        _ => "Dark"
    };

    internal static bool AllowsTransparency
    {
        get
        {
            if (SystemParameters.HighContrast || !SystemParameters.ClientAreaAnimation) return false;
            try
            {
                return Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "EnableTransparency", 1) is not 0;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                return false;
            }
        }
    }

    public static void Apply(AppThemeMode mode, CustomThemeColors? custom = null)
    {
        var app = Application.Current;
        if (app is null)
            return;

        var dict = mode switch
        {
            AppThemeMode.Light => LoadDictionary(LightUri),
            AppThemeMode.IconGold => LoadDictionary(IconGoldUri),
            AppThemeMode.Glass => LoadDictionary(GlassUri),
            _ => LoadDictionary(DarkUri)
        };

        if (mode == AppThemeMode.Custom && custom is not null)
            ApplyCustomOverrides(dict, custom);

        if (!AllowsTransparency || mode == AppThemeMode.Custom)
        {
            dict["AppBackdropBrush"] = dict["AppBackground"];
            dict["WorkspaceChrome"] = dict["PanelBackground"];
            dict["WorkspacePanel"] = dict["WorkspaceStripe"] = dict["PanelBackground"];
            dict["WorkspaceWash"] = dict["WorkspaceTile"] = dict["WorkspaceInset"] = dict["CardBackground"];
            dict["WorkspaceEdge"] = dict["BorderBrushSoft"];
            dict["WorkspaceHeader"] = dict["PanelBackground"];
            foreach (var key in new[] { "WorkspaceFlyout", "MenuDropdownBackground", "ComboDropdownBackground" })
                dict[key] = dict["CardBackground"];
        }

        dict["WorkspaceTexture"] = MaterialBrush(mode, AppearanceService.Preferences.WorkspaceMaterial, AllowsTransparency);
        var merged = app.Resources.MergedDictionaries;
        if (merged.Count == 0)
            merged.Add(dict);
        else
            merged[0] = dict;

        CurrentMode = mode;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    internal static string NormalizeMaterial(string? name) => name switch
    {
        "Obsidian" or "Ebony" or "None" => name,
        _ => "GoldVein"
    };

    internal static void RefreshMaterial()
    {
        if (Application.Current?.Resources.MergedDictionaries is { Count: > 0 } dictionaries)
            dictionaries[0]["WorkspaceTexture"] = MaterialBrush(CurrentMode,
                AppearanceService.Preferences.WorkspaceMaterial, AllowsTransparency);
    }

    // The brush spans the window once. No per-panel textures or work on telemetry updates.
    internal static Brush MaterialBrush(AppThemeMode mode, string? name, bool enabled)
    {
        var material = NormalizeMaterial(name);
        if (!enabled || material == "None" || mode is not (AppThemeMode.Dark or AppThemeMode.Glass))
            return Brushes.Transparent;

        var assembly = typeof(ThemeManager).Assembly.GetName().Name;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri($"pack://application:,,,/{assembly};component/Assets/Materials/{material}.jpg");
        image.EndInit();
        image.Freeze();
        var brush = new ImageBrush(image)
        {
            Stretch = Stretch.UniformToFill,
            Opacity = mode == AppThemeMode.Glass ? .56 : .68
        };
        brush.Freeze();
        return brush;
    }

    private static ResourceDictionary LoadDictionary(string packUri)
    {
        var dict = new ResourceDictionary { Source = new Uri(packUri, UriKind.Absolute) };
        // Clone into a mutable dictionary so Custom overrides don't dirty the cached source.
        var clone = new ResourceDictionary();
        foreach (var key in dict.Keys)
            clone[key] = dict[key];
        return clone;
    }

    private static void ApplyCustomOverrides(ResourceDictionary dict, CustomThemeColors c)
    {
        SetBrush(dict, "AccentBrush", c.Accent);
        SetBrush(dict, "AppBackground", c.AppBackground);
        SetBrush(dict, "PanelBackground", c.PanelBackground);
        SetBrush(dict, "CardBackground", c.CardBackground);
        SetBrush(dict, "BorderBrushSoft", c.Border);
        SetBrush(dict, "TextPrimary", c.TextPrimary);
        SetBrush(dict, "TextSecondary", c.TextSecondary);
        SetBrush(dict, "TextMuted", c.TextMuted);
        SetBrush(dict, "ScrollBarThumbDragBrush", c.Accent);
        SetBrush(dict, "ToolButtonBorder", c.Border);
        SetBrush(dict, "SplitterBackground", c.Border);
        SetBrush(dict, "ScrollBarGlyphBrush", c.TextSecondary);
    }

    private static void SetBrush(ResourceDictionary dict, string key, string hex)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            dict[key] = new SolidColorBrush(color);
        }
        catch
        {
            // keep previous
        }
    }

    public static CustomThemeColors CaptureCurrentAsCustom()
    {
        var app = Application.Current;
        string Hex(string key, string fallback)
        {
            if (app?.TryFindResource(key) is SolidColorBrush b)
                return $"#{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}";
            return fallback;
        }

        return new CustomThemeColors
        {
            Accent = Hex("AccentBrush", "#C8A34A"),
            AppBackground = Hex("AppBackground", "#0B0E12"),
            PanelBackground = Hex("PanelBackground", "#12171E"),
            CardBackground = Hex("CardBackground", "#0E131A"),
            Border = Hex("BorderBrushSoft", "#1E2530"),
            TextPrimary = Hex("TextPrimary", "#E6EAF0"),
            TextSecondary = Hex("TextSecondary", "#8A94A6"),
            TextMuted = Hex("TextMuted", "#5A6474")
        };
    }
}
