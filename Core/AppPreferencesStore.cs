using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Chassis_Master_Test_Suite.Map;

namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// Persisted UI preferences: language, theme, custom colors, map basemap.
/// Stored under %LocalAppData%\CMTS\app-preferences.json.
/// </summary>
public sealed class AppPreferences
{
    public int Version { get; set; } = 1;

    /// <summary>zh-CN | en</summary>
    public string Language { get; set; } = "zh-CN";

    /// <summary>Dark | Light | IconGold | Glass | Custom</summary>
    public string ThemeMode { get; set; } = "Dark";

    public string WorkspaceMaterial { get; set; } = "GoldVein";

    public CustomThemeColors? CustomColors { get; set; }

    public MapPreferences Map { get; set; } = new();

    /// <summary>Last successful CMTS Remote (Android) connection fields.</summary>
    public RemoteConnectionPreferences? Remote { get; set; }
    public List<RemoteConnectionPreferences> RemoteHistory { get; set; } = new();
}

public sealed class CustomThemeColors
{
    public string Accent { get; set; } = "#C8A34A";
    public string AppBackground { get; set; } = "#0B0E12";
    public string PanelBackground { get; set; } = "#12171E";
    public string CardBackground { get; set; } = "#0E131A";
    public string Border { get; set; } = "#1E2530";
    public string TextPrimary { get; set; } = "#E6EAF0";
    public string TextSecondary { get; set; } = "#8A94A6";
    public string TextMuted { get; set; } = "#5A6474";
}

public sealed class RemoteConnectionPreferences
{
    public string? DeviceId { get; set; }
    public string? DeviceLabel { get; set; }
    /// <summary>Last successful Android host / IP.</summary>
    public string? Host { get; set; }

    /// <summary>Last successful WebSocket port (default 8787).</summary>
    public int Port { get; set; } = 8787;

    /// <summary>Last successful WebSocket path (default /cmts/v1).</summary>
    public string Path { get; set; } = "/cmts/v1";

    /// <summary>Last successful pairing token (may be empty).</summary>
    public string? Token { get; set; }
}

public sealed class MapPreferences
{
    public bool BasemapEnabled { get; set; }

    /// <summary>Id of a preset source, or "custom".</summary>
    public string SourceId { get; set; } = "esri-imagery";

    /// <summary>XYZ template with {z}/{x}/{y} or {Z}/{X}/{Y}; used when SourceId == custom.</summary>
    public string? CustomUrlTemplate { get; set; }

    /// <summary>天地图 tk key for tdt-* sources (console.tianditu.gov.cn).</summary>
    public string? TiandituKey { get; set; }

    /// <summary>0..1 opacity of basemap tiles.</summary>
    public double Opacity { get; set; } = 0.92;
}

public static class AppPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string? StoragePathOverride { get; set; }

    public static string StoragePath =>
        !string.IsNullOrWhiteSpace(StoragePathOverride)
            ? StoragePathOverride!
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CMTS",
                "app-preferences.json");

    public static AppPreferences Load()
    {
        try
        {
            var path = StoragePath;
            if (!File.Exists(path))
                return new AppPreferences();

            var json = File.ReadAllText(path);
            var prefs = JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions);
            if (prefs is null)
                return new AppPreferences();

            prefs.Map ??= new MapPreferences();
            if (prefs.Remote is not null)
            {
                if (prefs.Remote.Port is < 1 or > 65535)
                    prefs.Remote.Port = 8787;
                if (string.IsNullOrWhiteSpace(prefs.Remote.Path))
                    prefs.Remote.Path = "/cmts/v1";
            }
            if (string.IsNullOrWhiteSpace(prefs.Language))
                prefs.Language = "zh-CN";
            if (string.IsNullOrWhiteSpace(prefs.ThemeMode))
                prefs.ThemeMode = "Dark";
            if (string.IsNullOrWhiteSpace(prefs.Map.SourceId))
                prefs.Map.SourceId = "esri-imagery";
            if (prefs.Map.Opacity is < 0.05 or > 1.0)
                prefs.Map.Opacity = 0.92;
            // Drop removed vector/topo/key-gated ids from older builds.
            if (!MapTileSources.IsKnownId(prefs.Map.SourceId))
                prefs.Map.SourceId = MapTileSources.DefaultId;

            return prefs;
        }
        catch
        {
            return new AppPreferences();
        }
    }

    public static void Save(AppPreferences preferences)
    {
        try
        {
            var dir = Path.GetDirectoryName(StoragePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            preferences.Map ??= new MapPreferences();
            var json = JsonSerializer.Serialize(preferences, JsonOptions);
            File.WriteAllText(StoragePath, json);
        }
        catch
        {
            // Best-effort.
        }
    }
}
