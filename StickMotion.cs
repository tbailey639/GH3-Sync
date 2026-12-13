namespace GH3_Sync;

// Integrate velocity in device-independent pixels, independently of the controller poll rate.
internal sealed class StickMotion
{
    private double _speed, _target;
    public bool Moving => _speed != 0 || _target != 0;

    public void Reset() => _speed = _target = 0;

    public void Sample(double axis)
    {
        double amount = Math.Clamp((Math.Abs(axis) - .22) / .78, 0, 1);
        _target = -Math.Sign(axis) * 1250 * amount * (.18 + .82 * amount);
        if (_speed * _target < 0) _speed = 0;
    }

    public double Advance(double seconds)
    {
        double dt = Math.Clamp(seconds, 0, .04);
        double tau = _target == 0 ? .032 : .075;
        double change = (_target - _speed) * (1 - Math.Exp(-dt / tau));
        _speed += change;
        if (_target == 0 && Math.Abs(_speed) < 2) _speed = 0;
        return _target * dt - change * tau;
    }
}
