using DeltaT.Core.Knowledge;
using DeltaT.Core.Monitoring;

namespace DeltaT.Core.Scoring;

public enum Verdict
{
    Calibrating,
    // The baseline is locked, but nothing comparable has happened since, so there is
    // no evidence to put a number on. Not health, and emphatically not a 100.
    AwaitingData,
    Fresh,       // 85–100
    Good,        // 70–84
    Aging,       // 50–69
    Degraded,    // 30–49
    RepasteNow,  // 0–29
}

public enum PatternHint
{
    None,
    LooksLikePaste,   // fast soak, throttle kisses, load-dependent excess
    LooksLikeDust,    // broad steady-state excess, elevated fans, normal soak
    Mixed,
}

/// <summary>One contributor to a score, kept structured so the UI can show
/// "why this number" honestly.</summary>
public sealed record ScoreReason(string Code, string Text, double PointsLost);

public sealed record ComponentScore(
    ComponentKind Kind,
    string Name,
    int Value,
    Verdict Verdict,
    bool Calibrating,
    double CalibrationProgress,     // 0..1, meaningful while calibrating — the smoothed, evidence-driven meter value (BaselineBuilder.MeterProgress), not raw confidence
    IReadOnlyList<ScoreReason> Reasons,
    PatternHint Hint,
    // While calibrating: the one thing holding the baseline back (empty once ready).
    string CalibrationConstraint = "",
    // A real number computed before the baseline has locked — shown as an estimate
    // with its confidence, never as a final verdict. False both for the pure
    // "not enough data yet" state and for a locked score.
    bool Provisional = false)
{
    public ScoringEngine.FanNormalization? Fan { get; init; }
    public ScoringEngine.PowerNormalization? Power { get; init; }

    /// <summary>The baseline is locked but nothing comparable has been measured against
    /// it yet, so there is no number to show. The score starts at 100 and comes DOWN on
    /// evidence, so an absence of evidence would otherwise read as a confident "100,
    /// Excellent" while every aspect honestly reads "--".</summary>
    public bool AwaitingData => Verdict == Verdict.AwaitingData;

    /// <summary>True when <see cref="Value"/> is a final reading judged against a locked
    /// baseline, as opposed to a calibrating, provisional or awaiting-data placeholder.
    /// Anything that records, compares or announces the number gates on this.</summary>
    public bool Scored => !Calibrating && !AwaitingData;

    // A newly locked comparison can still include the sessions used to learn it.
    public bool OverlapsLearningWindow { get; init; }

    // The dial rounds once after summing and capping all penalties. Rounding
    // each reason separately would sometimes explain a different score.
    public int? PointsLost => Scored || Provisional ? 100 - Value : null;

    public IEnumerable<ScoreReason> Deductions =>
        Reasons.Where(r => r.PointsLost > 0).OrderByDescending(r => r.PointsLost);

    /// <summary>The weighted fan+power-normalized excess over baseline (°C), the number
    /// behind the "running N° hotter" sentence, exposed so the UI can draw it as an
    /// instrument readout instead of prose. Null when nothing was comparable.</summary>
    public double? ExcessC { get; init; }

    /// <summary>The evidence behind <see cref="ExcessC"/>: the measured and learned rises,
    /// the corrections that made them comparable, and how much data took part. Lets the UI
    /// say what the verdict was measured from. Null when nothing was comparable.</summary>
    public ScoreBasis? Basis { get; init; }

    /// <summary>Why the component runs the way it does, ranked by confidence. The number
    /// says how healthy; this says what to do about it (and stops DeltaT reflexively
    /// blaming the paste). Null while calibrating, or when there's simply nothing to say.</summary>
    public ThermalDiagnosis? Diagnosis { get; init; }

    /// <summary>Per-subsystem health readout (paste, airflow, fans, mount, headroom,
    /// power state), from the same evidence as the diagnosis. Empty while calibrating
    /// without a provisional estimate.</summary>
    public IReadOnlyList<AspectHealth> Aspects { get; init; } = Array.Empty<AspectHealth>();

    public static ComponentScore CalibratingScore(ComponentKind kind, string name, double progress, IReadOnlyList<ScoreReason> reasons, string constraint = "") =>
        new(kind, name, 0, Verdict.Calibrating, true, progress, reasons, PatternHint.None, constraint);

    /// <summary>Locked baseline, nothing to compare against it yet: no number, no verdict,
    /// no cause. The aspects still ride along, so the subsystems that CAN be read without a
    /// comparison (headroom, throttling) show their state while the rest stay "--".</summary>
    public static ComponentScore AwaitingDataScore(
        ComponentKind kind, string name, IReadOnlyList<ScoreReason> reasons, IReadOnlyList<AspectHealth> aspects) =>
        new(kind, name, 0, Verdict.AwaitingData, false, 1.0, reasons, PatternHint.None) { Aspects = aspects };
}

/// <summary>What the number was actually measured from, so the UI can state the evidence
/// instead of asserting a method. Every field is a by-product of the comparison the engine
/// already ran (<see cref="ScoringEngine"/>'s weighted excess pass); nothing here feeds back
/// into the score. Null when no like-for-like comparison happened at all.</summary>
public sealed record ScoreBasis(
    // Weighted mean rise over ambient measured in the recent window, and the weighted mean
    // rise this machine learned for the same cells. The pair behind "running N° hotter".
    double MeasuredRiseC,
    double BaselineRiseC,
    // The corrections applied to make the two comparable (°C, signed, unrounded).
    double PowerCorrectionC,
    double FanCorrectionC,
    // How much recent data took part, and across how many (bucket, band) cells. Loaded
    // minutes are called out separately because an idle-dominated total flatters the
    // evidence: a week is mostly idle, and idle is the least diagnostic bucket there is.
    int MatchedMinutes,
    int LoadedMinutes,
    int CellsCompared,
    // The heaviest load bucket and the dominant ambient band the comparison drew on.
    LoadBucket TopBucket,
    int Band,
    // A cell had no same-band reference, so the nearest weather band was used.
    bool UsedAdjacentBand,
    // The recent window this was drawn from, and the thermal-limit hits inside it.
    double WindowHours,
    int ThrottleEvents,
    // Weighted package watts and fan rpm on both sides of the comparison. Present whenever
    // the sensors exist, correction or not, so the readout can show "matched" with its
    // evidence instead of going quiet on a machine that simply needed no correction.
    double? RecentW = null,
    double? BaselineW = null,
    double? RecentRpm = null,
    double? BaselineRpm = null);

/// <summary>Recent behaviour of one (bucket, ambient band) cell.</summary>
public sealed record RecentBucketObs(
    LoadBucket Bucket,
    int Band,
    int Minutes,
    double? DeltaAvg,
    double TempAvg,
    double TempMax,
    double? FanAvg,
    int ThrottleSampleCount,
    // Mean hotspot-to-edge gap (°C) when the sensor exposes a hotspot; null otherwise.
    double? GapAvg = null,
    // Mean package power (watts) over the cell; null when the sensor exposes no power.
    // Lets scoring compare thermal resistance (ΔT/P) instead of raw rise.
    double? PowerAvg = null,
    // Mean package power (watts) drawn by the OTHER paste component over the same minutes
    // (the discrete GPU's watts on a CPU cell, the CPU's on a GPU cell). A laptop shares one
    // heatpipe stack between the two, so the neighbour's heat lands in this component's rise:
    // measured on the dev laptop, holding CPU power at 13.5 W, CPU rise still moves 22.1 to
    // 30.6 °C as the GPU goes 5 to 35 W. Null on machines with one paste component, and on
    // legacy rows recorded before schema v9, in which case the response is fitted on this
    // component's watts alone exactly as before.
    double? CoPowerAvg = null);

public sealed record BaselineBucket(
    LoadBucket Bucket,
    int Band,
    double DeltaAvg,
    double? DeltaP95,
    double? FanAvg,
    int Minutes,
    // Mean absolute die temperature (°C) learned for this cell. The physical anchor
    // that lets scoring compare across ambient bands without inflating the rise:
    // ambient of this cell ≈ TempAvg − DeltaAvg. Null on legacy rows (pre-rebuild).
    double? TempAvg = null,
    // This machine's own healthy hotspot-to-edge gap (°C). Different GPU models run
    // very different natural gaps, so paste judgement on the gap is drift against
    // this, never a universal number. Null when no hotspot sensor exists.
    double? GapAvg = null,
    // Mean package power (watts) this cell's rise was learned at. When both baseline
    // and recent cells carry power, scoring compares thermal resistance (ΔT/P) so a
    // power-limit/undervolt/overclock change doesn't masquerade as paste drift.
    double? PowerAvg = null,
    // True for a power-tagged SUB-cell: an extra cell for the same (bucket, band) learned
    // at one power regime, sitting beside the blended cell so scoring can match a reading to
    // its own regime (boost on vs off) instead of the blended mean. It only participates in
    // the rise/power like-for-like match; it is excluded from every aggregate that assumes
    // one cell per (bucket, band) — the fan/gap means and the cross-band nearest-ambient pick —
    // so it can never double-count. The blended cell (never a sub-cell) remains the fallback.
    bool IsPowerSubcell = false,
    // Mean package power (watts) the OTHER paste component drew while this cell was learned.
    // See RecentBucketObs.CoPowerAvg: on a shared-heatpipe laptop the neighbour's watts are
    // part of what set this rise, so a baseline learned while the GPU sat idle is not
    // comparable to a gaming week until that difference is accounted for. Null on legacy
    // rows and single-component machines.
    double? CoPowerAvg = null);

/// <summary>Everything the engine needs. Assembled by ScoreCoordinator from the
/// database; the engine itself never touches clocks, sensors or storage.</summary>
public sealed record ScoreInput(
    ComponentKind Kind,
    string Name,
    IReadOnlyList<RecentBucketObs> Recent,
    IReadOnlyList<BaselineBucket> Baseline,
    double RecentWindowHours,
    int ThrottleEvents,
    double? SoakRateRecent,
    double? SoakRateBaseline,
    // Falling-edge cooldown rate (°C/min, positive): how fast the die sheds heat when
    // load drops. Degraded paste cools SLOWER, so recent < baseline is the warning sign
    // — the opposite direction to soak. Null until cooldown edges have been observed.
    double? CooldownRateRecent,
    double? CooldownRateBaseline,
    double? LimitC,
    ComponentProfile? Profile,
    bool BaselineReady,
    double CalibrationProgress,
    // True when the machine was dormant long enough that the learned baseline may
    // no longer describe the current physical setup (dust, cooler swap, unlogged
    // repaste). A confidence note only — it never moves the number.
    bool BaselineStale = false,
    int DormantDays = 0,
    // While calibrating: the binding constraint on baseline confidence, for the UI.
    string CalibrationConstraint = "",
    // Statistical confidence in the baseline data itself (independent of paste cure).
    // A provisional score is only shown once this is solid, so a thin, half-learned
    // baseline can't flash a misleading number before it locks.
    double CalibrationDataConfidence = 1.0,
    // True when a provisional score was already shown this epoch. The confidence
    // floor is an entry gate, not a hold requirement: once a number is on screen,
    // it keeps updating live instead of vanishing when a noisy session dips
    // confidence below the floor again.
    bool ProvisionalEverShown = false,
    // User override of the absolute concern temperature (°C). Overclockers run hot on
    // purpose and don't want warning spam from a stock magic number; when set, this
    // replaces the profile's ConcernC for the absolute-temperature check. Null = profile.
    double? ConcernOverrideC = null,
    // Whether the "no headroom left" near-silicon-limit warning is active. Off for
    // rigs deliberately pinned near TjMax. Real throttle EVENTS are always counted.
    bool HeadroomWarnings = true,
    // Intel-only (CPU): the chip is confirmed by its own MSRs to be held below the
    // configured PL2 by HEAT right now (thermal/PROCHOT limiter active, package power short
    // of PL2). Absolute corroboration that cooling, not the power budget, is the ceiling. It
    // sharpens (never creates) the diagnosis's transport-fault findings and floors headroom.
    // Left false whenever the deficit is by-design (a power/current limiter, boost off), so a
    // deliberately power-limited machine is never nudged toward a fault. Null-safe: default
    // false reproduces today's behaviour exactly on AMD and where the driver can't read it.
    bool CpuThermallyPowerConstrained = false);

public static class Verdicts
{
    public static Verdict FromScore(int score) => score switch
    {
        >= 85 => Verdict.Fresh,
        >= 70 => Verdict.Good,
        >= 50 => Verdict.Aging,
        >= 30 => Verdict.Degraded,
        _ => Verdict.RepasteNow,
    };

    // The score is OVERALL thermal health against this machine's own baseline; the
    // diagnosis names the cause. So the verdict words stay cause-neutral: "repaste now"
    // as a verdict would blame the paste even when the evidence says dust or a fan.
    public static string Label(this Verdict verdict) => verdict switch
    {
        Verdict.Calibrating => "Calibrating",
        Verdict.AwaitingData => "Waiting for load",
        Verdict.Fresh => "Excellent",
        Verdict.Good => "Good",
        Verdict.Aging => "Drifting, watch it",
        Verdict.Degraded => "Degraded, needs attention",
        _ => "Critical, act now",
    };

    /// <summary>The bare verdict word, for tight spots like the score dial where
    /// the full qualifier won't fit. The qualifier still shows in the hero
    /// title/detail, which has room to wrap.</summary>
    public static string ShortLabel(this Verdict verdict) => verdict switch
    {
        Verdict.Calibrating => "Calibrating",
        Verdict.AwaitingData => "Waiting",
        Verdict.Fresh => "Excellent",
        Verdict.Good => "Good",
        Verdict.Aging => "Drifting",
        Verdict.Degraded => "Degraded",
        _ => "Critical",
    };
}
