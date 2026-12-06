using System.Text.Json;

namespace GlassBar.Core.Config;

public sealed class GlassBarSettings
{
    public string ActiveThemeId { get; set; } = "liquid-glass-dark";
    public string StartMenuTheme { get; set; } = "light"; // "light" or "dark" matte Start Menu finish
    public string AccentColorHex { get; set; } = "#FF3A8EFF"; // Live UI accent color (Control Center, Start Menu, Settings, Dock, Calendar)
    public string FontFamily { get; set; } = "Outfit";    // Bundled geometric sans ("Outfit", "Plus Jakarta Sans", or system font)
    public bool IsCompactMode { get; set; } = false;
    public bool ShowOnAllMonitors { get; set; } = true;
    public bool FilterWindowsByMonitor { get; set; } = false;
    public bool EnableAnimations { get; set; } = true;
    public bool PerformanceMode { get; set; } = false;
    public bool HideNativeTaskbar { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool UseGlassStartMenu { get; set; } = true;

    // Draggable / customizable order of navbar elements
    public static readonly string[] DefaultSectionOrder =
        ["start", "apps", "music", "calendar", "bgapps", "network", "brightness", "volume", "clock"];

    public List<string> SectionOrder { get; set; } = [.. DefaultSectionOrder];

    // Live customizable Liquid Glass overrides
    public float BlurRadius { get; set; } = 26.0f;                   // 0..60 px
    public float FrostIntensityPercent { get; set; } = 38.0f;        // 0..100 % (luminous frosted satin & bevel)
    public float Saturation { get; set; } = 1.65f;                   // 1.0..2.0x
    public float TintOpacityPercent { get; set; } = 22.0f;           // 0..95 % (Dock dark/light background opacity)
    public float MenuBackgroundOpacityPercent { get; set; } = 82.0f; // 10..98 % (Menus dark/light background opacity)
    public float CapsuleHeight { get; set; } = 64.0f;                // 44..78
    public float CornerRadius { get; set; } = 22.0f;                 // 10..34
    public float IconSize { get; set; } = 32.0f;                     // 22..42
    public float HoverScale { get; set; } = 1.42f;                   // 1.10..1.65

    // Start button customization (width + custom static image or animated GIF)
    public float StartButtonWidth { get; set; } = 0f;      // 0 = auto square, or 40..180 DIP
    public string? StartButtonImagePath { get; set; }
    public bool StartButtonImageFill { get; set; } = true; // true = Remplir (cover), false = Image entière (contain)

    // Modular widgets & macOS Notifications
    public bool ShowClockWidget { get; set; } = true;
    public bool ShowMusicWidget { get; set; } = true;
    public bool ShowCalendarWidget { get; set; } = true;
    public bool ShowSystemClusterWidget { get; set; } = true;
    public bool EnableCalendarNotifications { get; set; } = true;
    public bool EnableAppUnreadBanners { get; set; } = true;
    public bool DoNotDisturb { get; set; } = false;
    public string NotificationSound { get; set; } = "glass"; // "glass", "note", "droplet", "chime", "none"
    public float NotificationSoundVolume { get; set; } = 0.72f; // 0.0..1.0

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SettingsDirectory
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlassBar");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

    public static GlassBarSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<GlassBarSettings>(File.ReadAllText(SettingsFilePath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.ClampRanges();
                    return loaded;
                }
            }
        }
        catch { }

        var defaults = new GlassBarSettings();
        defaults.Save();
        return defaults;
    }

    public void ClampRanges()
    {
        if (string.IsNullOrWhiteSpace(AccentColorHex) || !AccentColorHex.StartsWith('#') || (AccentColorHex.Length != 7 && AccentColorHex.Length != 9))
            AccentColorHex = "#FF3A8EFF";
        BlurRadius = Math.Clamp(BlurRadius, 0f, 60f);
        FrostIntensityPercent = Math.Clamp(FrostIntensityPercent, 0f, 100f);
        Saturation = Math.Clamp(Saturation, 1.0f, 2.0f);
        TintOpacityPercent = Math.Clamp(TintOpacityPercent, 0f, 95f);
        MenuBackgroundOpacityPercent = Math.Clamp(MenuBackgroundOpacityPercent, 10f, 98f);
        CapsuleHeight = Math.Clamp(CapsuleHeight, 44f, 78f);
        CornerRadius = Math.Clamp(CornerRadius, 10f, 34f);
        IconSize = Math.Clamp(IconSize, 22f, 42f);
        HoverScale = Math.Clamp(HoverScale, 1.05f, 1.65f);
        if (StartButtonWidth > 0f)
            StartButtonWidth = Math.Clamp(StartButtonWidth, 40f, 180f);
        NotificationSoundVolume = Math.Clamp(NotificationSoundVolume, 0f, 1f);
        if (NotificationSound is not ("glass" or "note" or "droplet" or "chime" or "none"))
            NotificationSound = "glass";
        NormalizeSectionOrder();
    }

    public void NormalizeSectionOrder()
    {
        var normalized = new List<string>(DefaultSectionOrder.Length);
        if (SectionOrder is not null)
        {
            foreach (var raw in SectionOrder)
            {
                string id = raw switch
                {
                    "gemini" => "music",
                    "media" => "calendar",
                    _ => raw
                };
                if (DefaultSectionOrder.Contains(id) && !normalized.Contains(id))
                    normalized.Add(id);
            }
        }
        foreach (var id in DefaultSectionOrder)
        {
            if (!normalized.Contains(id))
                normalized.Add(id);
        }
        SectionOrder = normalized;
    }

    public bool MoveSection(string sourceId, string targetId)
    {
        NormalizeSectionOrder();
        int from = SectionOrder.IndexOf(sourceId);
        int to = SectionOrder.IndexOf(targetId);
        if (from < 0 || to < 0 || from == to) return false;

        SectionOrder.RemoveAt(from);
        SectionOrder.Insert(to, sourceId);
        return true;
    }

    public void ResetSectionOrder()
    {
        SectionOrder = [.. DefaultSectionOrder];
    }

    public void ResetAppearanceDefaults()
    {
        BlurRadius = 26.0f;
        Saturation = 1.85f;
        TintOpacityPercent = 16.0f;
        CapsuleHeight = 64.0f;
        CornerRadius = 22.0f;
        IconSize = 32.0f;
        HoverScale = 1.42f;
        IsCompactMode = false;
        PerformanceMode = false;
    }

    public void Save()
    {
        try
        {
            ClampRanges();
            File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch { }
    }
}
