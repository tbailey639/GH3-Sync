namespace GH3_Sync;

public enum MenuAction { None, Up, Down, Left, Right, Select, Back, Songs, Favorite, PreviousPage, NextPage, Home }

// Ignore buttons held through activation or reconnection. Only directions repeat.
public sealed class MenuInput
{
    private bool _armed;
    private MenuAction _held;
    private long _repeatAt, _started;
    private MenuAction _stick;

    public void Reset() { _stick = MenuAction.None; _armed = false; _held = MenuAction.None; }

    public MenuAction Read(UnifiedControllerSnapshot pad, long now)
    {
        if (!pad.Connected) { Reset(); return MenuAction.None; }
        var action = Decode(pad);
        bool analog = action == MenuAction.None && pad.EffectiveGamepadMode && !pad.IsGuitarDevice;
        _stick = analog ? Direction(pad.MenuX, pad.MenuY) : MenuAction.None;
        if (analog) action = _stick;
        if (action == MenuAction.None)
        {
            _armed = true;
            _held = MenuAction.None;
            return action;
        }
        if (!_armed) return MenuAction.None;
        bool direction = action is MenuAction.Up or MenuAction.Down or MenuAction.Left or MenuAction.Right;
        if (_held != action)
        {
            _held = action;
            _started = now;
            _repeatAt = now + (analog ? 310 : 400);
            if (!direction) _armed = false;
            return action;
        }
        if (!direction || now < _repeatAt) return MenuAction.None;
        // One action per sample, even after a long frame or a layout stall.
        _repeatAt = now + (analog ? (long)Math.Clamp(160 - (now - _started) * 0.064, 55, 140) : 110);
        return action;
    }

    private MenuAction Direction(double x, double y)
    {
        // Keep the selected axis through small diagonal movements and thumb jitter.
        double ax = Math.Abs(x), ay = Math.Abs(y);
        if (_stick is MenuAction.Left or MenuAction.Right && ax >= .32 && ay < ax + .15 &&
            (x > 0) == (_stick == MenuAction.Right)) return _stick;
        if (_stick is MenuAction.Up or MenuAction.Down && ay >= .32 && ax < ay + .15 &&
            (y > 0) == (_stick == MenuAction.Up)) return _stick;
        if (Math.Max(ax, ay) < .46) return MenuAction.None;
        return ax > ay ? (x > 0 ? MenuAction.Right : MenuAction.Left)
                       : (y > 0 ? MenuAction.Up : MenuAction.Down);
    }

    private static MenuAction Decode(UnifiedControllerSnapshot pad)
    {
        bool xbox = pad.Backend == "XInput";
        bool guitar = pad.IsGuitarDevice || !pad.EffectiveGamepadMode;
        bool Button(uint xinput, int hid) => (pad.RawButtonsMask & (xbox ? xinput : 1u << hid)) != 0;
        if (pad.StartPressed) return MenuAction.Home;
        if (pad.BackPressed || (guitar ? pad.Frets[1] : Button(XInputNative.B, 2))) return MenuAction.Back;
        if (guitar ? pad.Frets[0] : Button(XInputNative.A, 1)) return MenuAction.Select;
        if (guitar ? pad.Frets[3] : Button(XInputNative.X, 0)) return MenuAction.Songs;
        if (guitar ? pad.Frets[2] : Button(XInputNative.Y, 3)) return MenuAction.Favorite;
        if (!guitar && Button(XInputNative.LEFT_SHOULDER, 4)) return MenuAction.PreviousPage;
        if (guitar ? pad.Frets[4] : Button(XInputNative.RIGHT_SHOULDER, 5)) return MenuAction.NextPage;
        if (pad.StrumUp) return MenuAction.Up;
        if (pad.StrumDown) return MenuAction.Down;
        if (pad.MenuLeft) return MenuAction.Left;
        if (pad.MenuRight) return MenuAction.Right;
        return MenuAction.None;
    }
}
