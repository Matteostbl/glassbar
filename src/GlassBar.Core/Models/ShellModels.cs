namespace GlassBar.Core.Models;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public sealed record MonitorDescriptor
{
    public required nint Handle { get; init; }
    public required string DeviceName { get; init; }
    public required string FriendlyName { get; init; }
    public required PixelRect Bounds { get; init; }
    public required PixelRect WorkArea { get; init; }
    public required uint DpiX { get; init; }
    public required uint DpiY { get; init; }
    public required bool IsPrimary { get; init; }
    public int RefreshRateHz { get; init; } = 144;

    public float ScaleFactor => DpiX / 96f;
    public bool IsPortrait => Bounds.Height > Bounds.Width;
}

public sealed record TrackedWindow
{
    public required nint Hwnd { get; init; }
    public required string Title { get; init; }
    public required string ProcessName { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string AppUserModelId { get; init; } = string.Empty;
    public string RelaunchCommand { get; init; } = string.Empty;
    public string RelaunchDisplayName { get; init; } = string.Empty;
    public string RelaunchIconPath { get; init; } = string.Empty;
    public required uint ProcessId { get; init; }
    public required nint MonitorHandle { get; init; }
    public required bool IsActive { get; init; }
    public required bool IsMinimized { get; init; }
    public required nint IconHandle { get; init; }
    public int UnreadCount { get; init; }
    public bool HasUnreadBadge { get; init; }
}

public sealed record DockAppItem
{
    public required string Name { get; init; }
    public required string ExecutablePath { get; init; }
    public string? Arguments { get; init; }
    public string? AppUserModelId { get; init; }
    public string? IconPath { get; init; }
    public required nint IconHandle { get; init; }
    public required bool IsPinned { get; init; }
    public required bool IsRunning { get; init; }
    public required bool IsActive { get; init; }
    public required bool IsMinimized { get; init; }
    public nint RunningHwnd { get; init; }
    public int UnreadCount { get; init; }
    public bool HasUnreadBadge { get; init; }
    public IReadOnlyList<TrackedWindow> OpenWindows { get; init; } = [];
}
