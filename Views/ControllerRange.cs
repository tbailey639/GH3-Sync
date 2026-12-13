using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace GH3_Sync.Views;

// Changes stay in the controller strip until the player confirms.
internal sealed class ControllerRange(FrameworkElement control)
{
    public FrameworkElement Control => control;
    public double Pending { get; private set; } = control is AmpKnobControl dial
        ? dial.Value : ((Slider)control).Value;

    public void Step(Key key)
    {
        if (control is AmpKnobControl dial)
        {
            Pending = dial.Step(Pending, key);
            return;
        }
        var slider = (Slider)control;
        double delta = key switch
        {
            Key.Up => slider.SmallChange,
            Key.Down => -slider.SmallChange,
            Key.PageUp => slider.LargeChange,
            Key.PageDown => -slider.LargeChange,
            _ => 0
        };
        Pending = Math.Clamp(Pending + delta, slider.Minimum, slider.Maximum);
    }

    public void Apply()
    {
        if (control is Slider slider)
            slider.SetCurrentValue(Slider.ValueProperty, Math.Clamp(Pending, slider.Minimum, slider.Maximum));
        else control.SetCurrentValue(AmpKnobControl.ValueProperty, Pending);
    }

    public string Description => control switch
    {
        AmpKnobControl dial => $"{dial.Header} {Pending:F1} {dial.Unit}",
        Slider { Name: "PlayerVolumeSlider" } => $"Preview volume {Pending:P0}",
        Slider { Name: "SettingsOverlayOpacitySlider" } => $"Overlay opacity {Pending:F0}%",
        _ => $"{AutomationProperties.GetName(control)} {Pending:F0}"
    };
}
