namespace GlassBar.Core.Config;

public sealed class GlassBarSettings
{
    public string ActiveThemeId { get; set; } = "liquid-glass-dark";
    public bool IsCompactMode { get; set; } = false;
    public bool ShowOnAllMonitors { get; set; } = true;
    public bool FilterWindowsByMonitor { get; set; } = false;
    public bool EnableAnimations { get; set; } = true;
    public bool PerformanceMode { get; set; } = false;
    public bool HideNativeTaskbar { get; set; } = true;

    // Modular widgets (all placed on the right of the apps)
    public bool ShowClockWidget { get; set; } = true;
    public bool ShowGeminiWidget { get; set; } = true;
    public bool ShowMediaCardWidget { get; set; } = true;
    public bool ShowSystemClusterWidget { get; set; } = true; // Network + Volume + Background Apps
}
