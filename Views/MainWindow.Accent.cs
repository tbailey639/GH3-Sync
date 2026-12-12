using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private string _activeTheme = "Dark";
    private double AccentMinimum => _activeTheme == "Contrast" ? 7 : 4.5;

    private void LoadThemeAccent(ResourceDictionary theme, string mode)
    {
        _activeTheme = mode;
        if (!AppConfig.Current.ThemeAccents.TryGetValue(mode, out var hex) ||
            !ThemeAccent.TryParse(hex, out var color) || ThemeAccent.Contrast(theme, color) < AccentMinimum) return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        foreach (var key in new[] { "AccentFlame", "AccentFlameText", "NavCheckedFg" }) theme[key] = brush;
    }

    private void SyncAccentEditor()
    {
        if (AccentHex == null) return;
        var color = ((SolidColorBrush)FindResource("AccentFlameText")).Color;
        AccentHex.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        UpdateAccentSample();
    }

    private void AccentHex_Changed(object sender, TextChangedEventArgs e) => UpdateAccentSample();

    private void UpdateAccentSample()
    {
        if (AccentStatus == null || ApplyAccent == null || AccentSample == null) return;
        ApplyAccent.IsEnabled = false;
        if (!ThemeAccent.TryParse(AccentHex.Text, out var color))
        {
            AccentSample.Background = null;
            AccentStatus.Text = "Enter six hexadecimal digits after #, such as #FFAA33.";
            return;
        }
        AccentSample.Background = new SolidColorBrush(color);
        var contrast = ThemeAccent.Contrast(Resources.MergedDictionaries[0], color);
        ApplyAccent.IsEnabled = contrast >= AccentMinimum;
        AccentStatus.Text = $"Minimum contrast on stage, cards and active navigation • {contrast:F2} to 1. " +
            (ApplyAccent.IsEnabled ? "Applies to accent text, selected navigation and highlights." :
             $"Choose a color with at least {AccentMinimum} to 1 contrast.");
    }

    private void PickAccent_Click(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.ColorDialog { FullOpen = true };
        if (ThemeAccent.TryParse(AccentHex.Text, out var color))
            picker.Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            AccentHex.Text = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
    }

    private void ApplyAccent_Click(object sender, RoutedEventArgs e)
    {
        UpdateAccentSample();
        if (!ApplyAccent.IsEnabled) return;
        AppConfig.Current.ThemeAccents[_activeTheme] = AccentHex.Text.ToUpperInvariant();
        ApplyTheme(_activeTheme, true);
    }

    private void ResetAccent_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.ThemeAccents.Remove(_activeTheme);
        ApplyTheme(_activeTheme, true);
    }
}
