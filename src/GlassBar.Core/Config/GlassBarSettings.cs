namespace GlassBar.Core.Config;

public sealed class GlassBarSettings
{
    public string ActiveThemeId { get; set; } = "liquid-glass-dark";
    public bool IsCompactMode { get; set; } = false;
    public bool ShowOnAllMonitors { get; set; } = true;
    public bool FilterWindowsByMonitor { get; set; } = false;
    public bool EnableAnimations { get; set; } = true;
    public bool PerformanceMode { get; set; } = false;
    public bool HideNativeTaskbar { get; set; } = false;

    // Modular widget visibility toggles
    public bool ShowSystemStatsWidget { get; set; } = true;
    public bool ShowMediaCardWidget { get; set; } = true;
    public bool ShowLiquidVolumeWidget { get; set; } = true;
}
