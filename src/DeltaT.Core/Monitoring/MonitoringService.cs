namespace DeltaT.Core.Monitoring;

public sealed record ThrottleEvent(DateTimeOffset TimestampUtc, ComponentKind Kind, string Name, double TemperatureC, double LimitC);

/// <summary>How fast a component heat-soaks when load slams from quiet to heavy.
/// Drying paste transfers heat poorly, so the die spikes faster — this is one of
/// the strongest degradation signals we have.</summary>
public sealed record SoakMeasurement(
    DateTimeOffset TimestampUtc,
    ComponentKind Kind,
    string Name,
    double StartTempC,
    double PeakTempC,
    double SecondsToPeak,
    double RatePerMinute,
    // True only when every sample of the measured load edge was taken on AC power.
    // Battery power limits throttle the watts, and the soak rate rides the watts
    // (dT/dt ≈ P/C), so a battery-limited edge is not comparable to an AC baseline.
    bool OnAcPower = true);

/// <summary>How fast a component sheds heat when a sustained load drops away. The
/// paste conducts heat OUT of the die just as it conducts it in, so degraded paste
/// cools slowly as well as heating fast — an independent corroboration of the soak
/// signal, observed on the opposite edge (whenever a game or render finishes), so a
/// machine used in long steady sessions still produces it. RatePerMinute is the
/// magnitude of the fall (°C/min, always positive).</summary>
public sealed record CooldownMeasurement(
    DateTimeOffset TimestampUtc,
    ComponentKind Kind,
    string Name,
    double StartTempC,
    double SettledTempC,
    double SecondsToSettle,
    double RatePerMinute,
    // True only when every sample from the heat-soaked load phase through the fall
    // was taken on AC power. A battery-limited load starts its cooldown from a
    // cooler die, which sheds fewer degrees per minute for reasons that are the
    // power limit, not the paste.
    bool OnAcPower = true);

/// <summary>Owns the sampling loop: reads the sensor source on a fixed interval,
/// keeps a recent in-memory window, and detects throttle/heat-soak events.
/// Persistence and scoring live elsewhere — this class only observes.</summary>
public sealed class MonitoringService : IAsyncDisposable
{
    private readonly ISensorSource _source;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private readonly List<SensorSnapshot> _window = new();
    private readonly Dictionary<string, SoakTracker> _soakTrackers = new();
    private readonly Dictionary<string, CooldownTracker> _cooldownTrackers = new();
    private readonly Dictionary<string, DateTimeOffset> _lastThrottleEvent = new();
    private static readonly TimeSpan ThrottleEventCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WindowSpan = TimeSpan.FromHours(1);

    private readonly object _syntheticGate = new();
    private int _syntheticDepth;
    private DateTimeOffset _syntheticUntil = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastSampleTs;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public event Action<SensorSnapshot>? SnapshotCaptured;
    public event Action<ThrottleEvent>? ThrottleDetected;
    public event Action<SoakMeasurement>? SoakMeasured;
    public event Action<CooldownMeasurement>? CooldownMeasured;
    public event Action<string, Exception>? Error;

    public MonitoringService(ISensorSource source, TimeSpan? interval = null)
    {
        _source = source;
        _interval = interval ?? TimeSpan.FromSeconds(2);
    }

    public TimeSpan Interval => _interval;

    private volatile bool _manualPause;
    private volatile bool _powerPause;
    public bool ManuallyPaused { get => _manualPause; set => _manualPause = value; }
    public bool PowerPaused => _powerPause;
    public bool IsPaused => _manualPause || _powerPause;

    // A power transition must never cancel a pause requested by the user.
    public void UpdatePowerPause(bool enabled, bool pluggedIn, bool energySaver, int? chargePercent)
    {
        _powerPause = enabled && (!pluggedIn || energySaver || chargePercent is < 40);
    }

    /// <summary>How long after DeltaT's own load stops the machine is still considered to be
    /// under it. The die is at synthetic temperature for a while after the burner exits, and
    /// those falling minutes are no more representative than the load that caused them.</summary>
    public static readonly TimeSpan SyntheticTail = TimeSpan.FromMinutes(3);

    /// <summary>True when this instant sits inside a stretch of DeltaT's OWN load (the
    /// fingerprint's burners), or its thermal tail. Such minutes must never be learned as
    /// baseline or compared as recent evidence: a diagnostic load is not a workload the
    /// machine actually does, and measured on a 140 W RTX 3060 the GPU burner reaches only
    /// ~120 W, so its minutes land in the full-load bucket at an operating point no real
    /// game produces. Left in, they became the recent window's only full-load evidence and
    /// the POWER readout reported the machine drawing 11% under its own baseline.</summary>
    public bool IsSyntheticLoad(DateTimeOffset ts)
    {
        lock (_syntheticGate)
            return _syntheticDepth > 0 || ts < _syntheticUntil;
    }

    /// <summary>Marks everything from now until the returned handle is disposed (plus
    /// <see cref="SyntheticTail"/>) as DeltaT's own load. Machine-wide by design rather than
    /// per component: CPU and GPU share one heatpipe stack, so burning one distorts the
    /// other's rise and its recorded neighbour watts too. Reentrant, and safe to dispose from
    /// any thread.</summary>
    public IDisposable BeginSyntheticLoad(TimeSpan? tail = null)
    {
        lock (_syntheticGate)
            _syntheticDepth++;
        return new SyntheticScope(this, tail ?? SyntheticTail);
    }

    private void EndSyntheticLoad(TimeSpan tail)
    {
        lock (_syntheticGate)
        {
            if (_syntheticDepth > 0)
                _syntheticDepth--;
            // Measure the tail on the SAMPLE clock, not the wall clock: it exists to cover the
            // die cooling back down, which is a property of the samples being taken, and it
            // keeps the rule the same whether the snapshots are live or replayed.
            DateTimeOffset from = _lastSampleTs ?? DateTimeOffset.UtcNow;
            DateTimeOffset until = from + tail;
            if (until > _syntheticUntil)
                _syntheticUntil = until;
        }
    }

    private sealed class SyntheticScope : IDisposable
    {
        private readonly MonitoringService _owner;
        private readonly TimeSpan _tail;
        private int _disposed;

        public SyntheticScope(MonitoringService owner, TimeSpan tail)
        {
            _owner = owner;
            _tail = tail;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.EndSyntheticLoad(_tail);
        }
    }

    public SensorSnapshot? Latest
    {
        get { lock (_gate) return _window.Count > 0 ? _window[^1] : null; }
    }

    public IReadOnlyList<SensorSnapshot> RecentWindow(TimeSpan span)
    {
        lock (_gate)
        {
            if (_window.Count == 0) return Array.Empty<SensorSnapshot>();
            DateTimeOffset cutoff = _window[^1].TimestampUtc - span;
            // Timestamps are appended in order, so find the first in-range index
            // instead of filtering the whole hour.
            int lo = 0, hi = _window.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (_window[mid].TimestampUtc < cutoff) lo = mid + 1;
                else hi = mid;
            }
            return _window.GetRange(lo, _window.Count - lo);
        }
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!IsPaused)
                    Capture();
            }
            catch (Exception ex)
            {
                Error?.Invoke("sensor read failed", ex);
            }

            try { await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One sampling step. Public so tests can drive the service without timers.</summary>
    public void Capture()
    {
        SensorSnapshot snap = _source.Read();

        lock (_gate)
        {
            _window.Add(snap);
            DateTimeOffset cutoff = snap.TimestampUtc - WindowSpan;
            while (_window.Count > 0 && _window[0].TimestampUtc < cutoff)
                _window.RemoveAt(0);
        }

        // DeltaT's own load manufactures every edge these detectors look for: a hard load
        // step, a heat soak to plateau, a fall when the burner exits. Measuring them would be
        // the app scoring its own stress test, so the trackers sit the stretch out and are
        // reset, discarding any half-measured edge that spans the boundary.
        bool synthetic;
        lock (_syntheticGate)
        {
            _lastSampleTs = snap.TimestampUtc;
            synthetic = _syntheticDepth > 0 || snap.TimestampUtc < _syntheticUntil;
        }

        foreach (ComponentReading c in snap.Components)
        {
            if (synthetic && c.Kind.HasPaste())
            {
                _soakTrackers.Remove(c.Id);
                _cooldownTrackers.Remove(c.Id);
                continue;
            }
            DetectThrottle(snap.TimestampUtc, c);
            DetectSoak(snap.TimestampUtc, c, snap.OnAcPower);
            DetectCooldown(snap.TimestampUtc, c, snap.OnAcPower);
        }

        SnapshotCaptured?.Invoke(snap);
    }

    private void DetectThrottle(DateTimeOffset ts, ComponentReading c)
    {
        if (!c.IsThrottling || c.TemperatureC is not { } t || c.ThrottleLimitC is not { } limit)
            return;
        if (_lastThrottleEvent.TryGetValue(c.Id, out DateTimeOffset last) && ts - last < ThrottleEventCooldown)
            return;
        _lastThrottleEvent[c.Id] = ts;
        ThrottleDetected?.Invoke(new ThrottleEvent(ts, c.Kind, c.Name, t, limit));
    }

    private void DetectSoak(DateTimeOffset ts, ComponentReading c, bool onAc)
    {
        if (!c.Kind.HasPaste() || c.TemperatureC is not { } temp || c.Bucket is not { } bucket)
            return;

        if (!_soakTrackers.TryGetValue(c.Id, out SoakTracker? tracker))
            _soakTrackers[c.Id] = tracker = new SoakTracker();

        SoakMeasurement? done = tracker.Advance(ts, c.Kind, c.Name, temp, bucket, onAc);
        if (done is not null)
            SoakMeasured?.Invoke(done);
    }

    private void DetectCooldown(DateTimeOffset ts, ComponentReading c, bool onAc)
    {
        if (!c.Kind.HasPaste() || c.TemperatureC is not { } temp || c.Bucket is not { } bucket)
            return;

        if (!_cooldownTrackers.TryGetValue(c.Id, out CooldownTracker? tracker))
            _cooldownTrackers[c.Id] = tracker = new CooldownTracker();

        CooldownMeasurement? done = tracker.Advance(ts, c.Kind, c.Name, temp, bucket, onAc);
        if (done is not null)
            CooldownMeasured?.Invoke(done);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            if (_loop is not null)
            {
                try { await _loop.ConfigureAwait(false); }
                catch { /* shutting down */ }
            }
            _cts.Dispose();
        }
        _source.Dispose();
    }

    /// <summary>State machine per component: wait for a calm stretch (quiet load,
    /// stable temp), then when load jumps to heavy, time how fast the temperature
    /// races to its peak over the next 90 seconds.</summary>
    private sealed class SoakTracker
    {
        private static readonly TimeSpan CalmRequired = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan MeasureSpan = TimeSpan.FromSeconds(90);
        private const double CalmTempSwing = 3.0;

        private enum Phase { Watching, Calm, Measuring }

        private Phase _phase = Phase.Watching;
        private DateTimeOffset _calmSince;
        private double _calmMin, _calmMax;
        private DateTimeOffset _measureStart;
        private double _startTemp, _peakTemp;
        private DateTimeOffset _peakAt;
        private bool _acClean;

        public SoakMeasurement? Advance(DateTimeOffset ts, ComponentKind kind, string name, double temp, LoadBucket bucket, bool onAc = true)
        {
            switch (_phase)
            {
                case Phase.Watching:
                    if (bucket is LoadBucket.Idle or LoadBucket.Light)
                    {
                        _phase = Phase.Calm;
                        _calmSince = ts;
                        _calmMin = _calmMax = temp;
                    }
                    return null;

                case Phase.Calm:
                    if (bucket is LoadBucket.Idle or LoadBucket.Light)
                    {
                        _calmMin = Math.Min(_calmMin, temp);
                        _calmMax = Math.Max(_calmMax, temp);
                        if (_calmMax - _calmMin > CalmTempSwing)
                        {
                            // Temperature is wandering — restart the calm clock.
                            _calmSince = ts;
                            _calmMin = _calmMax = temp;
                        }
                        return null;
                    }
                    if (bucket >= LoadBucket.Heavy && ts - _calmSince >= CalmRequired)
                    {
                        _phase = Phase.Measuring;
                        _measureStart = ts;
                        _startTemp = temp;
                        _peakTemp = temp;
                        _peakAt = ts;
                        // AC state matters from here: the measured edge IS the load, and
                        // battery power limits throttle the watts the edge rides on.
                        _acClean = onAc;
                        return null;
                    }
                    _phase = Phase.Watching; // medium load, or heavy/full without enough calm — not a clean edge
                    return null;

                case Phase.Measuring:
                    _acClean &= onAc;
                    if (temp > _peakTemp)
                    {
                        _peakTemp = temp;
                        _peakAt = ts;
                    }
                    bool loadDropped = bucket < LoadBucket.Medium;
                    bool timeUp = ts - _measureStart >= MeasureSpan;
                    if (!loadDropped && !timeUp)
                        return null;

                    _phase = Phase.Watching;
                    double seconds = Math.Max(1, (_peakAt - _measureStart).TotalSeconds);
                    double rise = _peakTemp - _startTemp;
                    if (rise < 5 || loadDropped && ts - _measureStart < TimeSpan.FromSeconds(20))
                        return null; // too small or too brief to mean anything
                    return new SoakMeasurement(ts, kind, name, _startTemp, _peakTemp, seconds, rise / seconds * 60.0, _acClean);

                default:
                    return null;
            }
        }
    }

    /// <summary>The falling-edge mirror of <see cref="SoakTracker"/>: wait until the
    /// die has been genuinely heat-soaked under sustained load, then when the load
    /// drops away, time how fast it sheds that heat over the next 90 seconds. Healthy
    /// paste dumps heat quickly; dried or pumped-out paste lets it linger. The rate is
    /// reported as a positive °C/min magnitude of the fall.</summary>
    private sealed class CooldownTracker
    {
        private static readonly TimeSpan HotRequired = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan MeasureSpan = TimeSpan.FromSeconds(90);

        private enum Phase { Watching, Hot, Measuring }

        private Phase _phase = Phase.Watching;
        private DateTimeOffset _hotSince;
        private double _hotMaxTemp;
        private DateTimeOffset _measureStart;
        private double _startTemp, _troughTemp;
        private DateTimeOffset _troughAt;
        private bool _acClean;

        public CooldownMeasurement? Advance(DateTimeOffset ts, ComponentKind kind, string name, double temp, LoadBucket bucket, bool onAc = true)
        {
            switch (_phase)
            {
                case Phase.Watching:
                    if (bucket >= LoadBucket.Heavy)
                    {
                        _phase = Phase.Hot;
                        _hotSince = ts;
                        _hotMaxTemp = temp;
                        // AC state matters from the LOAD phase on, not just the fall: a
                        // battery-limited load heats the die less, and a cooler die sheds
                        // fewer degrees per minute for reasons that are the power limit.
                        _acClean = onAc;
                    }
                    return null;

                case Phase.Hot:
                    _acClean &= onAc;
                    if (bucket >= LoadBucket.Medium)
                    {
                        // Still loaded — keep soaking. Track the hottest the die reached.
                        _hotMaxTemp = Math.Max(_hotMaxTemp, temp);
                        return null;
                    }
                    // Load dropped away. Only measure if the die was hot long enough to
                    // have actually heat-soaked — otherwise there's little heat to shed.
                    if (ts - _hotSince >= HotRequired)
                    {
                        _phase = Phase.Measuring;
                        _measureStart = ts;
                        _startTemp = temp;
                        _troughTemp = temp;
                        _troughAt = ts;
                        return null;
                    }
                    _phase = Phase.Watching;
                    return null;

                case Phase.Measuring:
                    _acClean &= onAc;
                    if (temp < _troughTemp)
                    {
                        _troughTemp = temp;
                        _troughAt = ts;
                    }
                    bool loadReturned = bucket >= LoadBucket.Medium;
                    bool timeUp = ts - _measureStart >= MeasureSpan;
                    if (!loadReturned && !timeUp)
                        return null;

                    _phase = Phase.Watching;
                    double seconds = Math.Max(1, (_troughAt - _measureStart).TotalSeconds);
                    double fall = _startTemp - _troughTemp;
                    if (fall < 5 || loadReturned && ts - _measureStart < TimeSpan.FromSeconds(20))
                        return null; // too small or too brief to mean anything
                    return new CooldownMeasurement(ts, kind, name, _startTemp, _troughTemp, seconds, fall / seconds * 60.0, _acClean);

                default:
                    return null;
            }
        }
    }
}
