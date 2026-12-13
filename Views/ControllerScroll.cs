using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GH3_Sync.Views;

internal sealed class ControllerScroll(Window owner, Func<double, ScrollViewer?> target)
{
    private readonly StickMotion _motion = new();
    private bool _attached;
    private long _sample;
    private TimeSpan? _frame;
    private double _fraction;
    private ScrollViewer? _viewer;

    public void Sample(UnifiedControllerSnapshot pad)
    {
        if (!pad.Connected || pad.IsGuitarDevice || !pad.EffectiveGamepadMode)
        {
            Stop();
            return;
        }
        _sample = Environment.TickCount64;
        _motion.Sample(pad.RightStickY);
        if (!_motion.Moving) { Stop(); return; }
        if (_attached) return;
        CompositionTarget.Rendering += Render;
        _attached = true;
    }

    public void Stop()
    {
        if (!_attached) return;
        CompositionTarget.Rendering -= Render;
        _attached = false;
        _frame = null;
        _viewer = null;
        _fraction = 0;
        _motion.Reset();
    }

    private void Render(object? sender, EventArgs args)
    {
        if (!owner.IsActive || !owner.IsEnabled || !owner.IsVisible || Environment.TickCount64 - _sample > 160)
        {
            Stop();
            return;
        }
        var now = ((RenderingEventArgs)args).RenderingTime;
        double delta = _motion.Advance((now - (_frame ?? now)).TotalSeconds);
        _frame = now;
        if (!_motion.Moving) { Stop(); return; }
        if (delta == 0) return;
        var view = target(delta);
        if (_viewer != view || _fraction * delta < 0) _fraction = 0;
        _viewer = view;
        if (view == null) return;
        _fraction += delta;
        double pixels = Math.Truncate(_fraction);
        _fraction -= pixels;
        double offset = Math.Clamp(view.VerticalOffset + pixels, 0, view.ScrollableHeight);
        if (offset != view.VerticalOffset) view.ScrollToVerticalOffset(offset);
    }
}
