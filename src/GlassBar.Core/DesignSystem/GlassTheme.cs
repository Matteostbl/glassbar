using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassBar.Core.DesignSystem;

public readonly record struct RgbaColor(byte A, byte R, byte G, byte B)
{
    public float Af => A / 255f;
    public float Rf => R / 255f;
    public float Gf => G / 255f;
    public float Bf => B / 255f;

    public static RgbaColor ParseHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return new RgbaColor(255, 255, 255, 255);

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
            span = span[1..];

        if (span.Length == 6)
        {
            byte r = byte.Parse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte g = byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte b = byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new RgbaColor(255, r, g, b);
        }

        if (span.Length == 8)
        {
            byte a = byte.Parse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte r = byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte g = byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte b = byte.Parse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new RgbaColor(a, r, g, b);
        }

        return new RgbaColor(255, 255, 255, 255);
    }
}

public sealed class GlassMaterialTokens
{
    public float BlurRadius { get; set; } = 22.0f;
    public float Saturation { get; set; } = 1.65f;
    public string TintColor { get; set; } = "#42141822";
    public string InnerSheenTopColor { get; set; } = "#36FFFFFF";
    public string InnerSheenBottomColor { get; set; } = "#08FFFFFF";
    public string RimHighlightTopColor { get; set; } = "#75FFFFFF";
    public string RimHighlightBottomColor { get; set; } = "#1EFFFFFF";
    public float RimThickness { get; set; } = 1.15f;
    public float ShadowOpacity { get; set; } = 0.42f;
    public float ShadowBlurRadius { get; set; } = 28.0f;
    public float ShadowOffsetY { get; set; } = 8.0f;
}

public sealed class TypographyTokens
{
    public string FontFamily { get; set; } = "Segoe UI Variable Display";
    public string PrimaryTextColor { get; set; } = "#F5FFFFFF";
    public string SecondaryTextColor { get; set; } = "#B0D8E4F8";
    public string AccentColor { get; set; } = "#FF64D2FF";
}

public sealed class LayoutTokens
{
    public float CapsuleHeight { get; set; } = 50.0f;
    public float CompactCapsuleHeight { get; set; } = 40.0f;
    public float CornerRadius { get; set; } = 25.0f;
    public float BottomMargin { get; set; } = 14.0f;
    public float SideMargin { get; set; } = 18.0f;
    public float CapsuleGap { get; set; } = 12.0f;
    public float HorizontalPadding { get; set; } = 12.0f;
    public float IconSize { get; set; } = 26.0f;
    public float IconSlotWidth { get; set; } = 42.0f;
    public float IconSlotGap { get; set; } = 4.0f;
}

public sealed class MotionTokens
{
    public float HoverScale { get; set; } = 1.16f;
    public float SpringDampingRatio { get; set; } = 0.62f;
    public int SpringPeriodMs { get; set; } = 55;
}

public sealed class GlassTheme
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Name { get; set; } = "Liquid Glass Dark";
    public string Id { get; set; } = "liquid-glass-dark";
    public bool IsDark { get; set; } = true;
    public GlassMaterialTokens Glass { get; set; } = new();
    public TypographyTokens Typography { get; set; } = new();
    public LayoutTokens Layout { get; set; } = new();
    public MotionTokens Motion { get; set; } = new();

    public static GlassTheme CreateDarkDefault() => new();

    public static GlassTheme CreateLightDefault() => new()
    {
        Name = "Liquid Glass Light",
        Id = "liquid-glass-light",
        IsDark = false,
        Glass = new GlassMaterialTokens
        {
            BlurRadius = 24.0f,
            Saturation = 1.75f,
            TintColor = "#5CECF2FA",
            InnerSheenTopColor = "#72FFFFFF",
            InnerSheenBottomColor = "#1AFFFFFF",
            RimHighlightTopColor = "#C8FFFFFF",
            RimHighlightBottomColor = "#48FFFFFF",
            RimThickness = 1.15f,
            ShadowOpacity = 0.22f,
            ShadowBlurRadius = 24.0f,
            ShadowOffsetY = 7.0f
        },
        Typography = new TypographyTokens
        {
            FontFamily = "Segoe UI Variable Display",
            PrimaryTextColor = "#EE10141C",
            SecondaryTextColor = "#B0283244",
            AccentColor = "#FF0078D4"
        }
    };

    public static GlassTheme LoadFromFileOrDefault(string path, bool fallbackLight = false)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                GlassTheme? parsed = JsonSerializer.Deserialize<GlassTheme>(json, JsonOptions);
                if (parsed is not null)
                    return parsed;
            }
        }
        catch
        {
            // Fall back safely to built-in tokens.
        }

        return fallbackLight ? CreateLightDefault() : CreateDarkDefault();
    }
}
