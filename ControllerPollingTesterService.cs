using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace GH3_Sync;

public record PollingTelemetry(
    int FrequencyHz,
    double IntervalMs,
    double JitterMs,
    string Rating,
    int TotalPackets,
    bool IsConnected,
    string DeviceType
);

public class ControllerPollingTesterService : IDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _testTask;
    private readonly object _lock = new();
    private PollingTelemetry _latest = new(0, 0, 0, "Idle", 0, false, "None");

    public event Action<PollingTelemetry>? OnTelemetryUpdated;

    public PollingTelemetry LatestTelemetry
    {
        get { lock (_lock) return _latest; }
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _testTask = Task.Run(() => RunPollingLoop(token), token);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _testTask?.Wait(200);
        }
        catch { }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _testTask = null;
        }
    }

    private void RunPollingLoop(CancellationToken token)
    {
        var samples = new ControllerSamples();
        var clock = Stopwatch.StartNew();
        double nextReport = 0;
        while (!token.IsCancellationRequested)
        {
            var pad = UnifiedControllerService.Poll(forMenu: true);
            double now = clock.Elapsed.TotalMilliseconds;
            samples.Observe(pad, now);
            if (now >= nextReport)
            {
                nextReport = now + 250;
                var report = samples.Report(now);
                lock (_lock) _latest = report;
                OnTelemetryUpdated?.Invoke(report);
            }
            Thread.Sleep(!pad.Connected ? 100 : pad.Backend == "XInput" ? 4 : 8);
        }
    }

    public void Dispose() => Stop();
}

// Count changes visible to the app. An idle controller cannot establish a rate.
internal sealed class ControllerSamples
{
    private readonly Queue<double> _intervals = new();
    private UnifiedControllerSnapshot? _previous;
    private double? _lastChange;
    private int _changes;

    public void Observe(UnifiedControllerSnapshot pad, double now)
    {
        var old = _previous;
        _previous = pad.Connected ? pad : null;
        if (!pad.Connected || old == null || old.Backend != pad.Backend || old.DeviceName != pad.DeviceName)
        {
            _intervals.Clear();
            _lastChange = null;
            _changes = 0;
            return;
        }
        if (old.RawButtonsMask == pad.RawButtonsMask && old.MenuX == pad.MenuX && old.MenuY == pad.MenuY &&
            old.RightStickY == pad.RightStickY && old.StrumUp == pad.StrumUp && old.StrumDown == pad.StrumDown &&
            old.LeftTrigger == pad.LeftTrigger && old.RightTrigger == pad.RightTrigger &&
            old.WhammyNormalized == pad.WhammyNormalized && old.TiltNormalized == pad.TiltNormalized &&
            old.MenuLeft == pad.MenuLeft && old.MenuRight == pad.MenuRight) return;
        _changes++;
        if (_lastChange is double last && now > last)
        {
            if (now - last > 500) _intervals.Clear();
            else
            {
                _intervals.Enqueue(now - last);
                if (_intervals.Count > 128) _intervals.Dequeue();
            }
        }
        _lastChange = now;
    }

    public PollingTelemetry Report(double now)
    {
        if (_previous == null) return new(0, 0, 0, "Connect a controller or guitar.", 0, false, "None");
        string device = _previous.DeviceName;
        if (_intervals.Count < 8 || _lastChange == null || now - _lastChange > 500)
            return new(0, 0, 0, $"{device} • Move a stick or strum repeatedly.", _changes, true, device);
        double mean = _intervals.Average();
        double jitter = Math.Sqrt(_intervals.Average(x => (x - mean) * (x - mean)));
        return new((int)Math.Round(1000 / mean), mean, jitter, $"{device} • {_intervals.Count} recent intervals",
            _changes, true, device);
    }
}
