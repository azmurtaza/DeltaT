using DeltaT.Core.Monitoring;
using DeltaT.Core.Scoring;
using DeltaT.Core.Storage;
using DeltaT.Core.Weather;
using Xunit;

namespace DeltaT.Core.Tests;

/// <summary>Feeds a scripted sequence of snapshots through the real service.</summary>
internal sealed class ScriptedSource : ISensorSource
{
    public bool SsdTemperatureEnabled { get; set; }
    public bool RamTemperatureEnabled { get; set; }
    private readonly Queue<SensorSnapshot> _script = new();

    public void Enqueue(SensorSnapshot snap) => _script.Enqueue(snap);

    public SensorSnapshot Read() => _script.Dequeue();

    public int Remaining => _script.Count;

    public void Dispose() { }
}

internal static class Snap
{
    public static readonly DateTimeOffset T0 = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    public static SensorSnapshot Cpu(DateTimeOffset ts, double temp, double load, bool throttling = false, bool onAc = true, double limit = 100, double? power = null) =>
        new(ts, onAc, new[]
        {
            new ComponentReading(ComponentKind.Cpu, "CPU", temp, null, load, null, power, null, throttling, limit),
        });
}

public class SoakTrackerTests
{
    [Fact]
    public void CalmThenSlam_MeasuresSoakRate()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        SoakMeasurement? measured = null;
        monitor.SoakMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        // 70 s of calm idle at ~50 °C…
        for (int i = 0; i < 35; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 50 + (i % 3) * 0.3, load: 5));
        // …then slam to heavy: 50 → 90 °C over 60 s, then plateau past the 90 s window.
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
        {
            double temp = Math.Min(90, 50 + i * (40 / 30.0));
            source.Enqueue(Snap.Cpu(t, temp, load: 95));
        }
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.NotNull(measured);
        Assert.Equal(50, measured!.StartTempC, 1.0);
        Assert.Equal(90, measured.PeakTempC, 1.0);
        Assert.InRange(measured.RatePerMinute, 25, 50); // 40 °C in ~60–90 s
    }

    [Fact]
    public void BatteryDuringTheLoadEdge_TaintsTheMeasurement()
    {
        // Same clean calm-then-slam as above, but the slam happens unplugged: battery
        // power limits throttle the watts the edge rides on, so the measurement must
        // carry OnAcPower=false and be kept out of the AC-only rate means.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        SoakMeasurement? measured = null;
        monitor.SoakMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 35; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 50 + (i % 3) * 0.3, load: 5));
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, Math.Min(90, 50 + i * (40 / 30.0)), load: 95, onAc: false));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.NotNull(measured);
        Assert.False(measured!.OnAcPower);
    }

    [Fact]
    public void PluggedInThroughout_MeasurementIsAcClean()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        SoakMeasurement? measured = null;
        monitor.SoakMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 35; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 50 + (i % 3) * 0.3, load: 5));
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, Math.Min(90, 50 + i * (40 / 30.0)), load: 95));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.NotNull(measured);
        Assert.True(measured!.OnAcPower);
    }

    [Fact]
    public void NoCalmBeforeLoad_NoMeasurement()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        SoakMeasurement? measured = null;
        monitor.SoakMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        // Bouncing between medium and heavy — never calm.
        for (int i = 0; i < 120; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 70 + (i % 10), load: i % 2 == 0 ? 55 : 95));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.Null(measured);
    }
}

public class CooldownTrackerTests
{
    [Fact]
    public void HotThenDrop_MeasuresCooldownRate()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        CooldownMeasurement? measured = null;
        monitor.CooldownMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        // 70 s of sustained heavy load at 90 °C so the die is genuinely heat-soaked…
        for (int i = 0; i < 35; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 95));
        // …then load drops to idle and the die sheds 90 → 55 °C over ~60 s, then plateaus.
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
        {
            double temp = Math.Max(55, 90 - i * (35 / 30.0));
            source.Enqueue(Snap.Cpu(t, temp, load: 3));
        }
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.NotNull(measured);
        Assert.Equal(90, measured!.StartTempC, 1.0);
        Assert.Equal(55, measured.SettledTempC, 1.5);
        Assert.InRange(measured.RatePerMinute, 25, 50); // 35 °C shed in ~60–90 s
    }

    [Fact]
    public void BatteryDuringTheHotPhase_TaintsTheMeasurement()
    {
        // The fall itself happens plugged in, but the LOAD that heated the die ran on
        // battery: the die starts its cooldown cooler than an AC load would leave it,
        // and a cooler die sheds fewer degrees per minute for reasons that are the
        // power limit, not the paste. The whole episode must read battery-tainted.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        CooldownMeasurement? measured = null;
        monitor.CooldownMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 35; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 95, onAc: false));
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, Math.Max(55, 90 - i * (35 / 30.0)), load: 3));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.NotNull(measured);
        Assert.False(measured!.OnAcPower);
    }

    [Fact]
    public void DropWithoutSustainedHeat_NoMeasurement()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        CooldownMeasurement? measured = null;
        monitor.CooldownMeasured += m => measured = m;

        DateTimeOffset t = Snap.T0;
        // Only ~20 s of heavy load (below the 60 s heat-soak requirement)…
        for (int i = 0; i < 10; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 88, load: 95));
        // …then idle. Too little soak to have real heat to shed → no clean measurement.
        for (int i = 0; i < 40; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, Math.Max(52, 88 - i * 2.0), load: 3));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.Null(measured);
    }
}

public class ThrottleDetectionTests
{
    [Fact]
    public void PowerPauseWaitsForAcChargeAndSaverAndRespectsManualPause()
    {
        var monitor = new MonitoringService(new ScriptedSource());
        monitor.UpdatePowerPause(true, false, false, 80);
        Assert.True(monitor.IsPaused);
        monitor.UpdatePowerPause(true, true, false, 39);
        Assert.True(monitor.IsPaused);
        monitor.UpdatePowerPause(true, true, true, 40);
        Assert.True(monitor.IsPaused);
        monitor.UpdatePowerPause(true, true, false, 40);
        Assert.False(monitor.IsPaused);
        monitor.ManuallyPaused = true;
        monitor.UpdatePowerPause(true, false, true, 20);
        monitor.UpdatePowerPause(true, true, false, 65);
        Assert.True(monitor.IsPaused);
        monitor.ManuallyPaused = false;
        monitor.UpdatePowerPause(false, false, true, 5);
        Assert.False(monitor.IsPaused);
        monitor.UpdatePowerPause(true, true, false, null);
        Assert.False(monitor.IsPaused);
    }

    [Fact]
    public void ThrottleEdge_FiresOnce_ThenRespectsCooldown()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        var events = new List<ThrottleEvent>();
        monitor.ThrottleDetected += events.Add;

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 99.5, load: 100, throttling: true));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.Single(events); // 2 minutes of continuous throttling = one event (10 min cooldown)
    }
}

public class SyntheticLoadSuppressionTests
{
    /// <summary>DeltaT's own load manufactures every edge the detectors look for: a hard load
    /// step, a soak to plateau, a fall when the burner exits. Measuring them would be the app
    /// scoring its own stress test.</summary>
    [Fact]
    public void TheAppsOwnBurn_ProducesNoSoakCooldownOrThrottleEvents()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        var soaks = new List<SoakMeasurement>();
        var cooldowns = new List<CooldownMeasurement>();
        var throttles = new List<ThrottleEvent>();
        monitor.SoakMeasured += soaks.Add;
        monitor.CooldownMeasured += cooldowns.Add;
        monitor.ThrottleDetected += throttles.Add;

        DateTimeOffset t = Snap.T0;
        using (monitor.BeginSyntheticLoad())
        {
            // The fingerprint's exact shape: settle at idle, slam to full until it plateaus
            // and throttles, then let it fall. Every one of these edges would otherwise be
            // measured, and the plateau is at a wattage no real workload produces.
            for (int i = 0; i < 45; i++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(Snap.Cpu(t, 50, load: 3));
            for (int i = 0; i < 90; i++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(Snap.Cpu(t, 60 + Math.Min(39, i), load: 100, throttling: i > 60));
            for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(Snap.Cpu(t, Math.Max(52, 99 - i), load: 3));
            while (source.Remaining > 0)
                monitor.Capture();
        }

        Assert.Empty(soaks);
        Assert.Empty(cooldowns);
        Assert.Empty(throttles);
    }

    /// <summary>Once the tail expires the detectors are live again, so suppressing the app's
    /// own load never costs a real measurement.</summary>
    [Fact]
    public void AfterTheTail_RealEdgesAreMeasuredAgain()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        var soaks = new List<SoakMeasurement>();
        monitor.SoakMeasured += soaks.Add;

        DateTimeOffset t = Snap.T0;

        // A burn, then its one-minute tail measured on the sample clock.
        using (monitor.BeginSyntheticLoad(tail: TimeSpan.FromMinutes(1)))
        {
            for (int i = 0; i < 30; i++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(Snap.Cpu(t, 95, load: 100));
            while (source.Remaining > 0)
                monitor.Capture();
        }
        for (int i = 0; i < 31; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 55, load: 5));

        // Past the tail now: a genuine calm-then-slam edge must be measured as usual.
        for (int i = 0; i < 40; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 50, load: 5));
        for (int i = 0; i < 55; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 60 + Math.Min(30, i), load: 90));
        while (source.Remaining > 0)
            monitor.Capture();

        Assert.Single(soaks);
    }
}

public class TelemetryPipelineTests : IDisposable
{
    private sealed class FixedAmbient : IAmbientProvider
    {
        public double? CurrentAmbientC { get; set; } = 30; // Warm band
        public bool IsStale { get; set; }
    }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"deltat-test-{Guid.NewGuid():N}.db");
    private readonly DeltaTDb _db;
    private readonly TelemetryRepository _repo;

    public TelemetryPipelineTests()
    {
        _db = new DeltaTDb(_dbPath);
        _repo = new TelemetryRepository(_db);
    }

    [Fact]
    public void MinuteAggregation_ComputesDeltasAndBuckets()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        DateTimeOffset t = Snap.T0;
        // 3 full minutes at heavy load, 90 °C, ambient 30 → delta 60.
        for (int i = 0; i < 90; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 80));
        // One extra sample to roll the last minute over.
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        long from = Snap.T0.AddMinutes(-1).ToUnixTimeSeconds();
        long to = Snap.T0.AddMinutes(10).ToUnixTimeSeconds();
        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU", from, to);

        BucketStat heavy = Assert.Single(stats, s => s.Bucket == LoadBucket.Heavy);
        Assert.Equal((int)AmbientBand.Warm, heavy.Band);
        Assert.True(heavy.OnAc);
        Assert.Equal(60, heavy.DeltaAvg!.Value, 1.0);
        Assert.Equal(90, heavy.TempAvg, 1.0);
        Assert.True(heavy.Minutes >= 3);
    }

    [Fact]
    public void DeltaTsOwnLoad_IsChartedButNeverLearned()
    {
        // The fingerprint's burners are a diagnostic, not a workload. Their minutes must not
        // reach the aggregates (the GPU burner draws ~120 W on a 140 W card, so they teach the
        // full-load bucket an operating point no game produces), but the raw samples stay so
        // the charts still show the run.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        DateTimeOffset t = Snap.T0;
        // 3 minutes of real heavy use, then 3 minutes of DeltaT's own burn, then roll over.
        for (int i = 0; i < 90; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 80));
        while (source.Remaining > 0)
            monitor.Capture();

        using (monitor.BeginSyntheticLoad())
        {
            for (int i = 0; i < 90; i++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(Snap.Cpu(t, 99, load: 100));
            while (source.Remaining > 0)
                monitor.Capture();
        }
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5));
        monitor.Capture();
        pipeline.Flush();

        long from = Snap.T0.AddMinutes(-1).ToUnixTimeSeconds();
        long to = Snap.T0.AddMinutes(20).ToUnixTimeSeconds();

        // The real heavy minutes are learned; the burn's full-load minutes are not there at all.
        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU", from, to);
        BucketStat heavy = Assert.Single(stats, s => s.Bucket == LoadBucket.Heavy);
        Assert.Equal(90, heavy.TempAvg, 1.0);
        Assert.DoesNotContain(stats, s => s.Bucket == LoadBucket.Max);

        // But the run is still in the raw history, so the 24 h chart shows the spike.
        var raw = _repo.GetSeries(ComponentKind.Cpu, "CPU", from, to, "raw");
        Assert.Contains(raw, p => p.TempAvg is { } v && v >= 98);
    }

    [Fact]
    public void TheThermalTail_IsHeldBackToo()
    {
        // The die is still at synthetic temperature after the burner exits, so the falling
        // minutes are no more representative than the load that caused them.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        monitor.BeginSyntheticLoad().Dispose();
        Assert.True(monitor.IsSyntheticLoad(DateTimeOffset.UtcNow));
        Assert.True(monitor.IsSyntheticLoad(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2)));
        Assert.False(monitor.IsSyntheticLoad(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void EventRateMeans_AreAcOnly_AndLegacyRowsCountAsAc()
    {
        // The rise comparison is AC-only end to end; the event-derived soak/cooldown
        // rates must be too, or a battery week reads "sheds heat slower" (a paste
        // tell). Events written before the tag existed count as AC, the same default
        // the samples table has always used.
        long ts = Snap.T0.ToUnixTimeSeconds();
        _repo.InsertEvent(ts + 1, "cooldown", "Cpu", "CPU", 0, "ac", """{"rate":30,"on_ac":1}""");
        _repo.InsertEvent(ts + 2, "cooldown", "Cpu", "CPU", 0, "battery", """{"rate":12,"on_ac":0}""");
        _repo.InsertEvent(ts + 3, "cooldown", "Cpu", "CPU", 0, "legacy", """{"rate":24}""");
        _repo.InsertEvent(ts + 4, "soak", "Cpu", "CPU", 0, "battery", """{"rate":8,"on_ac":0}""");

        // Mean of the AC row and the legacy row only: (30 + 24) / 2.
        Assert.Equal(27, _repo.GetAverageCooldownRate(ComponentKind.Cpu, ts, ts + 10)!.Value, 0.01);
        // The lone soak event is battery-tainted, so there is no usable soak mean at all.
        Assert.Null(_repo.GetAverageSoakRate(ComponentKind.Cpu, ts, ts + 10));
    }

    [Fact]
    public void MinuteAggregation_AveragesPackagePower()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        DateTimeOffset t = Snap.T0;
        // 3 minutes at heavy load drawing a steady 45 W.
        for (int i = 0; i < 90; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(new SensorSnapshot(t, true, new[]
            {
                new ComponentReading(ComponentKind.Cpu, "CPU", 90, null, 80, null, 45, null, false, 100),
            }));
        source.Enqueue(new SensorSnapshot(t.AddSeconds(2), true, new[]
        {
            new ComponentReading(ComponentKind.Cpu, "CPU", 50, null, 5, null, 10, null, false, 100),
        }));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU",
            Snap.T0.AddMinutes(-1).ToUnixTimeSeconds(), Snap.T0.AddMinutes(10).ToUnixTimeSeconds());
        BucketStat heavy = Assert.Single(stats, s => s.Bucket == LoadBucket.Heavy);
        Assert.NotNull(heavy.PowerAvg);
        Assert.Equal(45, heavy.PowerAvg!.Value, 1.0);
    }

    [Fact]
    public void PowerBandStats_SeparateRegimes_AndSubcellsRoundTrip()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        // The same heavy bucket, learned first at ~24 W (boost off, 80 °C) then at ~44 W
        // (boost on, 90 °C): 15 minutes in each regime.
        DateTimeOffset t = Snap.T0;
        foreach ((double watts, double temp) in new[] { (24.0, 80.0), (44.0, 90.0) })
            for (int s = 0; s < 15 * 30; s++, t += TimeSpan.FromSeconds(2))
                source.Enqueue(new SensorSnapshot(t, true, new[]
                {
                    new ComponentReading(ComponentKind.Cpu, "CPU", temp, null, 80, 4000, watts, null, false, 100),
                }));
        source.Enqueue(new SensorSnapshot(t.AddSeconds(2), true, new[]
        {
            new ComponentReading(ComponentKind.Cpu, "CPU", 50, null, 5, 1500, 10, null, false, 100),
        }));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        long from = Snap.T0.AddMinutes(-1).ToUnixTimeSeconds();
        long to = Snap.T0.AddMinutes(60).ToUnixTimeSeconds();
        var pstats = _repo.GetPowerBandStats(ComponentKind.Cpu, "CPU", from, to, BaselineBuilder.PowerBandWidthW);

        // Two distinct power bands for the one heavy bucket: ~24 W and ~44 W.
        var heavy = pstats.Where(s => s.Bucket == LoadBucket.Heavy).ToList();
        Assert.Contains(heavy, s => s.PowerAvg is > 20 and < 30);
        Assert.Contains(heavy, s => s.PowerAvg is > 40 and < 48);

        // Build the sub-cells and round-trip them through the store.
        var subs = BaselineBuilder.BuildPowerSubcells(1, ComponentKind.Cpu, "CPU", pstats, Snap.T0);
        Assert.True(subs.Count >= 2);
        _repo.UpsertBaselinePower(1, ComponentKind.Cpu, "CPU", subs);
        var back = _repo.GetBaselinePower(1, ComponentKind.Cpu, "CPU");
        Assert.Equal(subs.Count, back.Count);
        Assert.Contains(back, r => r.Bucket == LoadBucket.Heavy && r.PowerAvg is > 20 and < 30);
        Assert.Contains(back, r => r.Bucket == LoadBucket.Heavy && r.PowerAvg is > 40 and < 48);
    }

    [Fact]
    public void PowerNormalizedSessionMeans_TightenGpuWattageScatter_AndUnlockConfidence()
    {
        // A discrete GPU cell (Max, warm) learned across five game sessions at very different
        // wattages. Raw ΔT scatters with the watts, so the readiness gate used to read it as
        // un-lockable noise (the GPU "stuck at 80%" report). Transporting each session to the
        // cell's own operating point strips exactly that variance, leaving a tight lockable signal.
        //
        // The rise obeys the real fitted physics, ΔT = 15 + 0.35·W, NOT ΔT ∝ W: the correction
        // has to survive a constant offset, since that offset (rise measured over the OUTDOOR
        // temperature, plus board and VRM heat) is exactly what a watt ratio scales by mistake.
        const int band = (int)AmbientBand.Warm;
        const double intercept = 15.0, slope = 0.35;
        static double Rise(double w) => intercept + slope * w;
        long baseMinute = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        (double Power, double Delta)[] sessions =
        {
            (30, Rise(30)), (110, Rise(110)), (50, Rise(50)), (70, Rise(70)), (90, Rise(90)),
        };
        var rows = new List<MinuteAccum>();
        for (int si = 0; si < sessions.Length; si++)
        {
            long sessionStart = baseMinute + si * 3600; // 1 h apart, far past the 10-min session gap
            for (int m = 0; m < 10; m++)
                rows.Add(new MinuteAccum
                {
                    Minute = sessionStart + m * 60, Kind = ComponentKind.GpuDiscrete, Name = "GPU",
                    Bucket = LoadBucket.Max, Band = band, OnAc = true,
                    N = 30, TempSum = 30 * (sessions[si].Delta + 30), TempMin = 60, TempMax = 95,
                    LoadSum = 30 * 99, DeltaSum = sessions[si].Delta, DeltaN = 1,
                    PowerSum = sessions[si].Power, PowerN = 1,
                });
        }
        _repo.UpsertMinutes(rows);

        long from = baseMinute - 60, to = baseMinute + 6 * 3600;
        IReadOnlyList<double> raw = _repo.GetSessionMeanDeltas(
            ComponentKind.GpuDiscrete, "GPU", LoadBucket.Max, band, true, from, to, BaselineBuilder.SessionGapSeconds);
        // The response comes from the real path: cells this machine learned, fitted by the same
        // BaselineBuilder.FitResponse the readiness gate calls.
        var learned = new List<BucketStat>();
        foreach ((LoadBucket bucket, double w, int mins) in new[]
                 {
                     (LoadBucket.Idle, 10.0, 400), (LoadBucket.Light, 25.0, 200),
                     (LoadBucket.Medium, 50.0, 90), (LoadBucket.Heavy, 80.0, 60), (LoadBucket.Max, 110.0, 30),
                 })
            learned.Add(new BucketStat(bucket, band, true, mins, mins * 30,
                30 + Rise(w), 40, 95, 90, Rise(w), null, 0, null, w));

        ThermalResponse? fit = BaselineBuilder.FitResponse(learned);
        Assert.NotNull(fit);
        Assert.Equal(slope, fit!.SelfSlopeCPerW, 2);
        Assert.Equal(intercept, fit.InterceptC, 1);

        IReadOnlyList<double> norm = _repo.GetSessionMeanDeltasPowerNormalized(
            ComponentKind.GpuDiscrete, "GPU", LoadBucket.Max, band, true, from, to, BaselineBuilder.SessionGapSeconds, fit);

        Assert.Equal(5, raw.Count);
        Assert.Equal(5, norm.Count);
        Assert.True(raw.Max() - raw.Min() >= 15, "raw deltas should scatter with wattage");
        Assert.True(norm.Max() - norm.Min() <= 0.5,
            $"transported deltas should collapse to the cell's operating point, spread {norm.Max() - norm.Min():0.##}");

        // Feed both into the real readiness gate: raw scatter stays unlocked, normalized locks.
        var stat = new[] { new BucketStat(LoadBucket.Max, band, true, 50, 1500, 80, 60, 95, 90, 50, null, 0, null, 50) };
        var start = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var cured = start.AddHours(120);
        CalibrationState rawCal = BaselineBuilder.Assess(start, cured, stat,
            (b, bd) => b == LoadBucket.Max && bd == band ? raw : Array.Empty<double>(), 5, pasteIsFresh: false);
        CalibrationState normCal = BaselineBuilder.Assess(start, cured, stat,
            (b, bd) => b == LoadBucket.Max && bd == band ? norm : Array.Empty<double>(), 5, pasteIsFresh: false);

        Assert.False(rawCal.Ready, $"raw-ΔT scatter should stay unlocked, got {rawCal.Confidence}");
        Assert.True(normCal.Ready, $"power-normalized signal should lock, got {normCal.Confidence}");
    }

    [Fact]
    public void RawSamples_FlushInBatches_AndSurviveFinalFlush()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using (var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo))
        {
            DateTimeOffset t = Snap.T0;
            for (int i = 0; i < 7; i++, t += TimeSpan.FromSeconds(2)) // fewer than a batch
                source.Enqueue(Snap.Cpu(t, 60, load: 20));
            while (source.Remaining > 0)
                monitor.Capture();
        } // dispose flushes

        var series = _repo.GetSeries(ComponentKind.Cpu, "CPU",
            Snap.T0.AddMinutes(-1).ToUnixTimeSeconds(), Snap.T0.AddMinutes(5).ToUnixTimeSeconds(), "raw");
        Assert.Equal(7, series.Count);
    }

    [Fact]
    public void UpgradeFromV9PreservesHistoryWithoutInventingClocks()
    {
        long ts = Snap.T0.ToUnixTimeSeconds();
        _repo.InsertSamples(new[] { new RawSampleRow(ts, ComponentKind.Cpu, "CPU", 62, null, 30, null, 12, false, 25, true) });
        _repo.UpsertMinutes(new[] { new MinuteAccum
        {
            Minute = ts, Kind = ComponentKind.Cpu, Name = "CPU", Bucket = LoadBucket.Light, Band = 2, OnAc = true,
            N = 1, TempSum = 62, TempMin = 62, TempMax = 62,
        } });
        _repo.RollupHour(ts);
        // Recreate the previous schema around the saved readings.
        using (var connection = _db.Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                ALTER TABLE samples DROP COLUMN clock_mhz;
                ALTER TABLE agg_minute DROP COLUMN clock_sum;
                ALTER TABLE agg_minute DROP COLUMN clock_n;
                ALTER TABLE agg_hour DROP COLUMN clock_sum;
                ALTER TABLE agg_hour DROP COLUMN clock_n;
                PRAGMA user_version = 9;
                """;
            cmd.ExecuteNonQuery();
        }
        var upgraded = new TelemetryRepository(new DeltaTDb(_dbPath));
        foreach (var resolution in new[] { "raw", "minute", "hour" })
        {
            var point = Assert.Single(upgraded.GetSeries(ComponentKind.Cpu, "CPU", ts, ts + 60, resolution));
            Assert.Equal(62d, point.TempAvg);
            Assert.Null(point.ClockMhz);
        }
    }

    [Theory]
    [InlineData("P-Core #1", true)]
    [InlineData("E-Core #4", true)]
    [InlineData("CPU Core #12", true)]
    [InlineData("Core #3", true)]
    [InlineData("Bus Speed", false)]
    [InlineData("Ring/LLC", false)]
    public void RecognizesOnlyCoreClocks(string name, bool expected) =>
        Assert.Equal(expected, HardwareSensorSource.IsCoreClock(name));

    [Theory]
    [InlineData(ComponentKind.Cpu)]
    [InlineData(ComponentKind.GpuDiscrete)]
    public void ClockHistoryPreservesSampleTimesAndWeightsOnlyMeasuredClocks(ComponentKind kind)
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);
        foreach (var (seconds, mhz) in new (int, double?)[] { (0, 900), (10, 1500), (15, null), (60, 1800), (120, 0) })
        {
            var reading = new ComponentReading(kind, "Device", 65, null, 45, null, 25, null, false, 95, CoreClockMhz: mhz);
            source.Enqueue(new SensorSnapshot(Snap.T0.AddSeconds(seconds), true, new[] { reading }));
            monitor.Capture();
        }
        pipeline.Flush();
        long ts = Snap.T0.ToUnixTimeSeconds();
        IReadOnlyList<SeriesPoint> Read(string resolution) =>
            _repo.GetSeries(kind, "Device", ts, ts + 180, resolution);
        var samples = _repo.GetClocksByMinute(kind, ts, ts + 180);
        Assert.Equal(new ClockSample(ts + 10, 1500), samples[ts][1]);
        Assert.Null(samples[ts][2].Mhz);
        Assert.Equal(900d, Read("raw")[0].ClockMhz);
        Assert.Equal(1200d, Read("minute")[0].ClockMhz);
        Assert.Null(Read("minute")[2].ClockMhz);
        _repo.RollupHour(ts);
        Assert.Equal(1400d, Assert.Single(Read("hour")).ClockMhz);
        _repo.RollupHours(ts, ts + 3600);
        Assert.Equal(1400d, Assert.Single(Read("hour")).ClockMhz);
    }

    [Fact]
    public void PowerHistoryWeightsMeasuredSamplesAndPreservesMissingReadings()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);
        var start = new DateTimeOffset(2026, 7, 1, 13, 0, 0, TimeSpan.Zero);
        source.Enqueue(Snap.Cpu(start, 60, 20, power: 10));
        source.Enqueue(Snap.Cpu(start.AddSeconds(10), 60, 20, power: 20));
        source.Enqueue(Snap.Cpu(start.AddMinutes(1), 75, 80, power: 60));
        source.Enqueue(Snap.Cpu(start.AddMinutes(2), 65, 20));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();
        long ts = start.ToUnixTimeSeconds();
        _repo.RollupHour(ts);
        IReadOnlyList<SeriesPoint> Read(string resolution) =>
            _repo.GetSeries(ComponentKind.Cpu, "CPU", ts, ts + 180, resolution);
        Assert.Equal(10d, Read("raw")[0].PowerW);
        var minutes = Read("minute");
        Assert.Equal(15d, minutes[0].PowerW);
        Assert.Null(minutes[2].PowerW);
        Assert.Equal(30d, Assert.Single(Read("hour")).PowerW);
    }

    [Fact]
    public void HourRollup_MatchesMinuteSums()
    {
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        // Cross an hour boundary: 61 minutes of light load.
        DateTimeOffset hourStart = new(2026, 7, 1, 13, 0, 0, TimeSpan.Zero);
        DateTimeOffset t = hourStart;
        for (int i = 0; i < 61 * 6; i++, t += TimeSpan.FromSeconds(10))
            source.Enqueue(Snap.Cpu(t, 65, load: 25));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();
        _repo.RollupHour(hourStart.ToUnixTimeSeconds());

        // Flush now also rolls the hour in progress, so the 61st minute's hour exists
        // too — query just the first hour.
        var hourly = _repo.GetSeries(ComponentKind.Cpu, "CPU",
            hourStart.ToUnixTimeSeconds(), hourStart.AddMinutes(59).ToUnixTimeSeconds(), "hour");
        SeriesPoint hour = Assert.Single(hourly);
        Assert.Equal(65, hour.TempAvg!.Value, 0.5);
    }

    [Fact]
    public void UnknownAmbient_LandsInBandMinusOne_AndIsExcludableByScoring()
    {
        var source = new ScriptedSource();
        var ambient = new FixedAmbient { CurrentAmbientC = null };
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, ambient, _repo);

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 80));
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU",
            Snap.T0.AddMinutes(-1).ToUnixTimeSeconds(), Snap.T0.AddMinutes(10).ToUnixTimeSeconds());
        Assert.All(stats.Where(s => s.Bucket == LoadBucket.Heavy), s =>
        {
            Assert.Equal(-1, s.Band);
            Assert.Null(s.DeltaAvg);
        });
    }

    [Fact]
    public void StaleAmbient_IsTreatedAsUnknown_NotBandedWithYesterdaysWeather()
    {
        // Weather unreachable for hours: the cached value must not band new samples —
        // a day-old 20° stamped onto a heatwave poisons the learned deltas.
        var source = new ScriptedSource();
        var ambient = new FixedAmbient { CurrentAmbientC = 20, IsStale = true };
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, ambient, _repo);

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
            source.Enqueue(Snap.Cpu(t, 90, load: 80));
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU",
            Snap.T0.AddMinutes(-1).ToUnixTimeSeconds(), Snap.T0.AddMinutes(10).ToUnixTimeSeconds());
        Assert.All(stats.Where(s => s.Bucket == LoadBucket.Heavy), s =>
        {
            Assert.Equal(-1, s.Band);
            Assert.Null(s.DeltaAvg);
        });
    }

    [Fact]
    public void PasteComponentWithoutLoadReading_IsNotFiledAsIdle()
    {
        // A CPU minute with no load sensor can't be attributed to a bucket; filing it
        // under Idle would teach the idle baseline gaming temperatures.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
        {
            source.Enqueue(new SensorSnapshot(t, true, new[]
            {
                new ComponentReading(ComponentKind.Cpu, "CPU", 90, null, LoadPercent: null, null, null, null, false, 100),
                new ComponentReading(ComponentKind.Storage, "SSD", 45, null, LoadPercent: null, null, null, null, false, null),
            }));
        }
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5));
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        long from = Snap.T0.AddMinutes(-1).ToUnixTimeSeconds();
        long to = Snap.T0.AddMinutes(10).ToUnixTimeSeconds();
        // CPU minutes with unknown load were skipped entirely…
        Assert.DoesNotContain(_repo.GetBucketStats(ComponentKind.Cpu, "CPU", from, to),
            s => s.Bucket == LoadBucket.Idle && s.TempAvg > 80);
        // …while the SSD (no load sensor by design) still accumulates history.
        Assert.NotEmpty(_repo.GetBucketStats(ComponentKind.Storage, "SSD", from, to));
    }

    [Fact]
    public void HourRollup_RepairsHolesFromEarlierSessions_OnRestart()
    {
        // Session 1 ends mid-hour and disposes without a rollup for that hour (a crash
        // wouldn't even flush); session 2 must repair it so 7d/30d charts have no hole.
        DateTimeOffset hourStart = new(2026, 7, 1, 13, 0, 0, TimeSpan.Zero);
        var source1 = new ScriptedSource();
        var monitor1 = new MonitoringService(source1);
        var pipeline1 = new TelemetryPipeline(monitor1, new FixedAmbient(), _repo);
        DateTimeOffset t = hourStart;
        for (int i = 0; i < 20 * 6; i++, t += TimeSpan.FromSeconds(10)) // 20 min of samples…
            source1.Enqueue(Snap.Cpu(t, 65, load: 25));
        while (source1.Remaining > 0)
            monitor1.Capture();
        GC.KeepAlive(pipeline1); // …then "crash": no Dispose, no Flush, no hour rollup

        var source2 = new ScriptedSource();
        var monitor2 = new MonitoringService(source2);
        using var pipeline2 = new TelemetryPipeline(monitor2, new FixedAmbient(), _repo);
        source2.Enqueue(Snap.Cpu(hourStart.AddHours(3), 60, load: 20)); // next launch
        monitor2.Capture();

        var hourly = _repo.GetSeries(ComponentKind.Cpu, "CPU",
            hourStart.ToUnixTimeSeconds(), hourStart.AddHours(1).ToUnixTimeSeconds(), "hour");
        SeriesPoint hour = Assert.Single(hourly);
        Assert.Equal(65, hour.TempAvg!.Value, 0.5);
    }

    [Fact]
    public void CpuMinutes_InheritChassisFan_WhenCpuHasNoFanSensor()
    {
        // Laptops rarely expose the CPU fan; the GPU fan is the chassis proxy so
        // fan-normalized scoring can see manual overrides on the CPU side too.
        var source = new ScriptedSource();
        var monitor = new MonitoringService(source);
        using var pipeline = new TelemetryPipeline(monitor, new FixedAmbient(), _repo);

        DateTimeOffset t = Snap.T0;
        for (int i = 0; i < 60; i++, t += TimeSpan.FromSeconds(2))
        {
            source.Enqueue(new SensorSnapshot(t, true, new[]
            {
                new ComponentReading(ComponentKind.Cpu, "CPU", 90, null, 80, null, null, null, false, 100),
                new ComponentReading(ComponentKind.GpuDiscrete, "GPU", 70, null, 40, 5000, null, null, false, 87),
            }));
        }
        source.Enqueue(Snap.Cpu(t.AddSeconds(2), 50, load: 5)); // roll the last minute over
        while (source.Remaining > 0)
            monitor.Capture();
        pipeline.Flush();

        var stats = _repo.GetBucketStats(ComponentKind.Cpu, "CPU",
            Snap.T0.AddMinutes(-1).ToUnixTimeSeconds(), Snap.T0.AddMinutes(10).ToUnixTimeSeconds());
        BucketStat heavy = Assert.Single(stats, s => s.Bucket == LoadBucket.Heavy);
        Assert.NotNull(heavy.FanAvg);
        Assert.Equal(5000, heavy.FanAvg!.Value, 1.0);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }
}

public class SimulatedSourceTests
{
    private static double AvgHeavyDelta(SimScenario scenario)
    {
        var sim = new SimulatedSensorSource(scenario, fixedAmbientC: 32, startUtc: Snap.T0, seed: 7);
        var deltas = new List<double>();
        for (int i = 0; i < 3600; i++) // 2 simulated hours
        {
            SensorSnapshot snap = sim.Read();
            ComponentReading cpu = snap.Find(ComponentKind.Cpu)!;
            if (cpu.Bucket >= LoadBucket.Heavy && cpu.TemperatureC is { } temp)
                deltas.Add(temp - 32);
        }
        Assert.True(deltas.Count > 50, "simulation never reached heavy load");
        return deltas.Average();
    }

    [Fact]
    public void DegradedPaste_RunsMeaningfullyHotterThanHealthy_AtHeavyLoad()
    {
        double healthy = AvgHeavyDelta(SimScenario.Healthy);
        double degraded = AvgHeavyDelta(SimScenario.DegradedPaste);
        Assert.True(degraded - healthy > 5, $"healthy Δ{healthy:0.#}, degraded Δ{degraded:0.#}");
    }
}
