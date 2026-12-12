using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace GH3_Sync.Views;

internal static class ThemeAccent
{
    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (hex is not { Length: 7 } || hex[0] != '#' ||
            !uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb)) return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    private static double Luminance(Color color)
    {
        static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
    }

    public static double Contrast(ResourceDictionary theme, Color color)
    {
        Color Read(string key) => ((SolidColorBrush)theme[key]).Color;
        var stage = Read("BgStage");
        double fg = Luminance(color);
        return new[] { "BgStage", "BgCard", "BgCardAlt", "NavCheckedBg" }.Min(key =>
        {
            var bg = Read(key);
            byte Blend(byte front, byte back) => (byte)((front * bg.A + back * (255 - bg.A) + 127) / 255);
            var surface = Color.FromRgb(Blend(bg.R, stage.R), Blend(bg.G, stage.G), Blend(bg.B, stage.B));
            var lum = Luminance(surface);
            return (Math.Max(lum, fg) + .05) / (Math.Min(lum, fg) + .05);
        });
    }
}
