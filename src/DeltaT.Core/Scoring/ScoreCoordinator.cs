using DeltaT.Core.Knowledge;
using DeltaT.Core.Monitoring;
using DeltaT.Core.Storage;

namespace DeltaT.Core.Scoring;

/// <summary>Assembles ScoreInputs from the database and runs the engine for every
/// pasted component (CPU + discrete GPU). Owns the epoch lifecycle: first run
/// starts epoch 0; a repaste starts the next epoch with a fresh learning window.
///
/// Locks are per component: CPU and GPU earn confidence at their own pace, so a
/// machine that games (GPU locks fast) but rarely loads the CPU doesn't freeze the
/// CPU's still-thin learning window the moment the GPU is ready. Each lock carries
/// an "earned" marker so a lock written by anything other than a genuine confidence
/// pass can be recognised and healed later.</summary>
public sealed class ScoreCoordinator
{
    private readonly TelemetryRepository _repo;
    private readonly SettingsStore _settings;
    private readonly ThermalProfile _profile;
    private readonly Func<SensorSnapshot?> _latestSnapshot;
    private readonly Func<double, string> _fmtTemp;
    private readonly CoolingProfileStore _profiles;
    private readonly object _gate = new();

    private Dictionary<ComponentKind, ComponentScore> _latest = new();
    private bool _wasReady;
    private bool _scopeWasReady;
    private RepasteReport? _pendingRepasteReport;
    private readonly HashSet<(ComponentKind Kind, int Mode)> _unfreezeLogged = new();

    /// <summary>Dormancy beyond which the learned baseline is treated as unverified:
    /// the physical setup (dust, fans, an unlogged repaste) may have drifted while
    /// DeltaT wasn't watching, so the score deserves a "recalibrate me" flag.</summary>
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromDays(45);

    /// <summary>How long after a lock its learning window can still be faithfully
    /// re-assessed. Minute aggregates are pruned at 90 days; past ~80 the window's
    /// data is (partially) gone and a re-assessment would be judging thin air.</summary>
    private static readonly TimeSpan LockReassessableFor = TimeSpan.FromDays(80);

    public event Action<IReadOnlyDictionary<ComponentKind, ComponentScore>>? ScoresUpdated;

    /// <summary>The reference regime changed under DeltaT's feet (a cooling setup was switched,
    /// added or forgotten). Everything on screen is still the previous setup's verdict, so the
    /// host rescores immediately instead of leaving the old numbers up until the next timed
    /// pass. Raised on whichever thread made the change; the handler owns getting off it.</summary>
    public event Action? RegimeChanged;

    /// <summary>Set when a Compute() pass sees this epoch's own components turn ready for the
    /// first time. Scoped to <see cref="EpochKinds"/>: after a CPU-only repaste the GPU is still
    /// locked and ready, and that must not read as the new CPU baseline having landed.</summary>
    public bool BaselineJustBecameReady { get; private set; }

    /// <summary>True once any pasted component has a locked baseline.</summary>
    public bool IsBaselineReady => _wasReady;

    /// <summary>The machine was dormant long enough (see <see cref="StaleThreshold"/>)
    /// that the current baseline can no longer be trusted without recalibration.</summary>
    public bool BaselineStale { get; private set; }

    /// <summary>How many days DeltaT was off before this run, when that gap tripped staleness.</summary>
    public int DormantDays { get; private set; }

    public ScoreCoordinator(
        TelemetryRepository repo,
        SettingsStore settings,
        ThermalProfile profile,
        Func<SensorSnapshot?> latestSnapshot,
        Func<double, string>? fmtTemp = null)
    {
        _repo = repo;
        _settings = settings;
        _profile = profile;
        _latestSnapshot = latestSnapshot;
        _fmtTemp = fmtTemp ?? (t => $"{t:0} °C");
        _profiles = new CoolingProfileStore(settings);

        if (_settings.GetInt(SettingsKeys.BaselineEpoch) is null)
        {
            _settings.SetInt(SettingsKeys.BaselineEpoch, 0);
            _settings.SetTimestamp(SettingsKeys.BaselineEpochStart, DateTimeOffset.UtcNow);
            _settings.Set(SettingsKeys.BaselineEpochReason, "initial");
        }

        BackfillBaselineLock(DateTimeOffset.UtcNow);

        // A verdict may only be announced once per epoch. Installs that locked under
        // builds without the marker have already heard theirs (or never will get a
        // faithful one) — grandfather them silently instead of re-toasting on update.
        if (AnyLockExists() && _settings.GetInt(SettingsKeys.BaselineOutcomeReportedEpoch) is null)
            _settings.SetInt(SettingsKeys.BaselineOutcomeReportedEpoch, Epoch);

        DetectDormancy(DateTimeOffset.UtcNow);
    }

    /// <summary>How long the old fixed-window code learned before locking a baseline.
    /// Used only to reconstruct a lock point for baselines learned before this build.</summary>
    private static readonly TimeSpan LegacyLearningWindow = TimeSpan.FromDays(7);

    /// <summary>One-shot upgrade path for baselines learned under the old fixed-window
    /// code, which carried no lock timestamp. Only rows written by those builds count:
    /// they predate the temp_avg column, so a stored baseline where ANY row carries the
    /// absolute-temperature anchor was written by the confidence model and must NOT
    /// freeze the still-growing window. (Treating the confidence model's own provisional
    /// rows as a legacy lock was the "calibration stuck at 0%" bug: any app restart in
    /// the first days froze the learning window at whatever idle data existed, and the
    /// meter could never move again.)</summary>
    private void BackfillBaselineLock(DateTimeOffset now)
    {
        if (_settings.GetTimestamp(SettingsKeys.BaselineLockedUtc) is not null)
            return;
        IReadOnlyList<BaselineRow> rows = _repo.GetBaseline(Epoch);
        if (rows.Count == 0 || rows.Any(r => r.TempAvg is not null))
            return; // nothing learned yet, or provisional rows from the confidence model

        DateTimeOffset approxLock = EpochStart + LegacyLearningWindow;
        _settings.SetTimestamp(SettingsKeys.BaselineLockedUtc, approxLock < now ? approxLock : now);
    }

    /// <summary>One-shot at startup: if DeltaT sat idle past the stale threshold and a
    /// locked baseline exists, flag it for recalibration. Non-destructive — the
    /// baseline stays put until the user acts.</summary>
    private void DetectDormancy(DateTimeOffset now)
    {
        if (_settings.GetTimestamp(SettingsKeys.LastSeenUtc) is not { } lastSeen)
            return;
        int gapDays = (int)Math.Max(0, (now - lastSeen).TotalDays);
        if (gapDays >= StaleThreshold.TotalDays && AnyLockExists())
        {
            BaselineStale = true;
            DormantDays = gapDays;
        }
    }

    public int Epoch => _settings.GetInt(SettingsKeys.BaselineEpoch) ?? 0;

    public DateTimeOffset EpochStart => _settings.GetTimestamp(SettingsKeys.BaselineEpochStart) ?? DateTimeOffset.UtcNow;

    private string EpochReason => _settings.Get(SettingsKeys.BaselineEpochReason) ?? "initial";

    /// <summary>The components the current epoch actually reset. CPU and GPU learn, lock and
    /// score independently, so a repaste or recalibration can name just one of them; the other
    /// keeps the baseline it already earned (its rows are carried into the new epoch by
    /// <see cref="StartNewEpoch"/>). An empty or missing marker means "all of them", which is
    /// what every epoch written before this build was.</summary>
    public IReadOnlyList<ComponentKind> EpochKinds
    {
        get
        {
            string? raw = _settings.Get(SettingsKeys.BaselineEpochKinds);
            if (string.IsNullOrWhiteSpace(raw))
                return PastedKinds;
            var kinds = new List<ComponentKind>(PastedKinds.Length);
            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Enum.TryParse(part, out ComponentKind kind) && PastedKinds.Contains(kind))
                    kinds.Add(kind);
            }
            return kinds.Count > 0 ? kinds : PastedKinds;
        }
    }

    /// <summary>When this component's current learning window began. A component left out of a
    /// scoped repaste/recalibration keeps the start of the epoch it was last reset in, so
    /// bumping the epoch for its neighbour cannot restart its calibration.</summary>
    private DateTimeOffset EpochStartFor(ComponentKind kind) =>
        _settings.GetTimestamp($"{SettingsKeys.BaselineEpochStart}.{kind}") ?? EpochStart;

    /// <summary>The reference regime DeltaT is currently scoring against: the ambient source
    /// (outside weather or a fixed indoor temperature) paired with the active cooling setup,
    /// encoded by <see cref="Regime"/>. Everything scored, learned and locked is keyed by it,
    /// so incomparable regimes keep entirely separate baselines and one is never compared
    /// against another. Read live from settings, so a toggle or a setup switch takes effect on
    /// the next scoring pass. With no cooling setups declared this is exactly the 0 or 1 that
    /// shipped before them.</summary>
    public int ActiveMode => ActiveRegime.Id;

    public Regime ActiveRegime => new(
        _settings.GetBool(SettingsKeys.IndoorFixedMode, false) ? 1 : 0,
        _profiles.ActiveId);

    /// <summary>The cooling setups this machine has declared, and which one is in use.</summary>
    public CoolingProfileStore Profiles => _profiles;

    /// <summary>When the current fixed-indoor reference began. Fixed mode floors its learning and
    /// recent windows here, so aggregate rows tagged before the reference was set (or under a
    /// previous fixed temperature) never feed the current fixed baseline.</summary>
    private DateTimeOffset? FixedSince => _settings.GetTimestamp(SettingsKeys.IndoorFixedSince);

    /// <summary>The window floor for a mode: the epoch start, except fixed mode also floors at the
    /// moment its current indoor reference began, whichever is later. Weather mode is unaffected.</summary>
    public DateTimeOffset EffectiveEpochStart(int mode) => FloorForMode(EpochStart, mode);

    /// <summary>The window floor for one component: its own epoch start (which a scoped
    /// repaste/recalibration may have left behind at an earlier epoch), floored as above.</summary>
    public DateTimeOffset EffectiveEpochStart(ComponentKind kind, int mode) => FloorForMode(EpochStartFor(kind), mode);

    /// <summary>A regime's window floor: the epoch start, raised to the moment the regime's own
    /// reference began where it has one. Fixed-indoor mode floors at when its current indoor
    /// temperature was set, and a cooling setup floors at when it was declared, because no
    /// aggregate row carries either tag before then. Weather + default setup is unaffected,
    /// which is every install that touches neither feature.</summary>
    private DateTimeOffset FloorForMode(DateTimeOffset epochStart, int mode)
    {
        Regime regime = Regime.FromId(mode);
        DateTimeOffset floor = epochStart;
        if (regime.AmbientMode == 1 && FixedSince is { } fs && fs > floor)
            floor = fs;
        if (_profiles.SinceUtc(regime.Profile) is { } ps && ps > floor)
            floor = ps;
        return floor;
    }

    /// <summary>Whether a mode has any locked baseline yet (any component). Used by Settings to
    /// decide when the first-time "this mode needs to calibrate" warning is warranted.</summary>
    public bool HasBaseline(int mode) => PastedKinds.Any(k => LockFor(k, mode) is not null);

    /// <summary>The pasted components this machine actually has sensors for, in dashboard order.
    /// Settings uses it to offer a repaste/recalibrate scope: a desktop with no readable GPU, or a
    /// machine whose only GPU is integrated, should never be asked to choose.</summary>
    public IReadOnlyList<ComponentKind> ScorableKinds
    {
        get
        {
            if (_latestSnapshot() is not { } snap)
                return PastedKinds;
            var present = PastedKinds.Where(k => snap.Components.Any(c => c.Kind == k)).ToList();
            return present.Count > 0 ? present : PastedKinds;
        }
    }

    /// <summary>Fixed mode has begun learning at least once (a reference timestamp exists).</summary>
    public bool FixedModeStarted => FixedSince is not null;

    /// <summary>Mark fixed mode's reference as beginning now, if it never has. Called the first
    /// time fixed mode is enabled, so its learning window floors at the switch-on moment (there is
    /// no fixed-tagged data before it) without disturbing an existing fixed baseline on a re-enable.</summary>
    public void EnsureFixedModeStarted(DateTimeOffset nowUtc)
    {
        if (FixedSince is null)
            _settings.SetTimestamp(SettingsKeys.IndoorFixedSince, nowUtc);
    }

    /// <summary>Restart fixed-mode calibration because its indoor reference changed. The old fixed
    /// baseline measured rise against a different indoor temperature, so its rows and lock are
    /// dropped and the learning floor moves to now: fixed-tagged aggregates captured at the old
    /// reference sit before the floor and are ignored. Weather mode is never touched.</summary>
    public void ResetFixedBaseline(DateTimeOffset nowUtc)
    {
        _settings.SetTimestamp(SettingsKeys.IndoorFixedSince, nowUtc);
        // Every cooling setup's fixed-mode baseline was measured against the old indoor
        // reference, not just the one the user happens to be in, so all of them go.
        foreach (int mode in AllModes.Where(m => Regime.FromId(m).AmbientMode == 1).ToList())
            DropRegime(mode);
        _wasReady = false;
        _scopeWasReady = false;
    }

    /// <summary>Forget one regime entirely: its learned rows, its lock and its display markers.
    /// The other regimes, and all history, are untouched.</summary>
    private void DropRegime(int mode)
    {
        foreach (ComponentKind kind in PastedKinds)
        {
            ClearLock(kind, mode);
            _settings.Set($"{SettingsKeys.BaselineMeterPeak}.{kind}{ModeSuffix(mode)}", "");
            _settings.Set($"{SettingsKeys.BaselineScoreShown}.{kind}{ModeSuffix(mode)}", "");
        }
        _repo.DeleteBaselineForMode(Epoch, mode);
    }

    // ------------------------------------------------------- cooling setups

    /// <summary>Declare a cooling setup and switch to it. Nothing is wiped and nothing
    /// recalibrates: the setup DeltaT was just in keeps its baseline exactly as it was, and the
    /// new one starts learning its own from this moment. Switching back and forth costs
    /// nothing, which is the whole point for someone who turns a cooler pad up and down.</summary>
    public CoolingProfile AddCoolingProfile(string name, DateTimeOffset nowUtc)
    {
        CoolingProfile profile = _profiles.Add(name, nowUtc);
        _profiles.SetActive(profile.Id);
        _wasReady = false;
        _scopeWasReady = false;
        RegimeChanged?.Invoke();
        return profile;
    }

    /// <summary>Switch which cooling setup is in use. On-data only ever compares to that
    /// setup's baseline, so no reading crosses from one airflow arrangement to another.</summary>
    public void SetCoolingProfile(int id)
    {
        if (id == _profiles.ActiveId)
            return;
        _profiles.SetActive(id);
        _wasReady = false;
        _scopeWasReady = false;
        RegimeChanged?.Invoke();
    }

    /// <summary>Forget a cooling setup and everything it learned. Its rows measured a machine
    /// under an airflow arrangement the user says no longer exists, so keeping them would only
    /// let a future setup inherit them. History and every other setup are untouched.</summary>
    public void RemoveCoolingProfile(int id)
    {
        if (id == CoolingProfile.DefaultId)
            return;
        DropRegime(new Regime(0, id).Id);
        DropRegime(new Regime(1, id).Id);
        _profiles.Remove(id);
        _wasReady = false;
        _scopeWasReady = false;
        RegimeChanged?.Invoke();
    }

    /// <summary>Whether a cooling setup has ever locked a baseline (in either ambient mode).
    /// Settings uses it to tell a setup that is still learning from one that is scoring.</summary>
    public bool CoolingProfileHasBaseline(int id) =>
        PastedKinds.Any(k => LockFor(k, new Regime(0, id).Id) is not null
                             || LockFor(k, new Regime(1, id).Id) is not null);

    // ------------------------------------------------------------- lock plumbing

    private static ComponentKind[] PastedKinds { get; } = { ComponentKind.Cpu, ComponentKind.GpuDiscrete };

    /// <summary>Every regime this install could have rows for: both ambient sources across
    /// every declared cooling setup. Used where a change is physical and must invalidate all of
    /// them (a repaste), so a setup the user isn't currently in can't keep a stale reference.</summary>
    private IEnumerable<int> AllModes =>
        _profiles.All().SelectMany(p => new[] { new Regime(0, p.Id).Id, new Regime(1, p.Id).Id });

    /// <summary>Settings-key suffix for a regime. The weather + default-setup regime uses the
    /// original, unsuffixed keys so an existing install's locks/markers keep working byte for
    /// byte, and the fixed-indoor regime keeps the ".fixed" it already had.</summary>
    private static string ModeSuffix(int mode) => Regime.FromId(mode).KeySuffix;

    private static string LockKey(ComponentKind kind, int mode) => $"{SettingsKeys.BaselineLockedUtc}.{kind}{ModeSuffix(mode)}";

    private static string EarnedKey(ComponentKind kind, int mode) => $"{SettingsKeys.BaselineLockEarned}.{kind}{ModeSuffix(mode)}";

    /// <summary>This component's lock for a mode. Weather mode falls back to the pre-per-component
    /// global key (legacy installs); fixed mode has no legacy global.</summary>
    private DateTimeOffset? LockFor(ComponentKind kind, int mode) => mode == 0
        ? _settings.GetTimestamp(LockKey(kind, 0)) ?? _settings.GetTimestamp(SettingsKeys.BaselineLockedUtc)
        : _settings.GetTimestamp(LockKey(kind, mode));

    private bool LockEarned(ComponentKind kind, int mode) => _settings.GetBool(EarnedKey(kind, mode), false);

    private void SetLock(ComponentKind kind, DateTimeOffset ts, bool earned, int mode)
    {
        _settings.SetTimestamp(LockKey(kind, mode), ts);
        _settings.SetBool(EarnedKey(kind, mode), earned);
    }

    /// <summary>Clears one component's lock for a mode. In weather mode, if the lock came from the
    /// shared legacy key, the other components inherit it as their own per-component lock first, so
    /// healing one component never silently unlocks another.</summary>
    private void ClearLock(ComponentKind kind, int mode)
    {
        if (mode == 0 && _settings.GetTimestamp(SettingsKeys.BaselineLockedUtc) is { } global)
        {
            foreach (ComponentKind other in PastedKinds)
            {
                if (other != kind && _settings.GetTimestamp(LockKey(other, 0)) is null)
                    _settings.SetTimestamp(LockKey(other, 0), global);
            }
            _settings.Set(SettingsKeys.BaselineLockedUtc, "");
        }
        _settings.Set(LockKey(kind, mode), "");
        _settings.Set(EarnedKey(kind, mode), "");
    }

    /// <summary>Any baseline ever locked, in any mode (plus the legacy global key). Used by
    /// startup grandfather/dormancy logic, which cares only whether this machine has ever
    /// earned a reference.</summary>
    private bool AnyLockExists() =>
        _settings.GetTimestamp(SettingsKeys.BaselineLockedUtc) is not null
        || AllModes.Any(m => PastedKinds.Any(k => _settings.GetTimestamp(LockKey(k, m)) is not null));

    // ---------------------------------------------------------------- scoring

    /// <summary>Consumed once by the remarks layer to surface a just-computed repaste
    /// verdict through the normal remark → toast pipe. Returns null after the read.</summary>
    public RepasteReport? ConsumeRepasteReport()
    {
        lock (_gate)
        {
            RepasteReport? r = _pendingRepasteReport;
            _pendingRepasteReport = null;
            return r;
        }
    }

    public IReadOnlyDictionary<ComponentKind, ComponentScore> Latest
    {
        get { lock (_gate) return _latest; }
    }

    public IReadOnlyDictionary<ComponentKind, ComponentScore> Compute(DateTimeOffset nowUtc)
    {
        var results = new Dictionary<ComponentKind, ComponentScore>();
        SensorSnapshot? snap = _latestSnapshot();
        if (snap is null)
            return results;

        int mode = ActiveMode;
        bool anyReady = false, scopeReady = false;
        IReadOnlyList<ComponentKind> scope = EpochKinds;

        foreach (ComponentReading c in snap.Components.Where(c => c.Kind.HasPaste()))
        {
            // Per component: a CPU-only repaste must not restart the GPU's learning window.
            ComponentScore score = ScoreComponent(c, EffectiveEpochStart(c.Kind, mode), nowUtc, mode, out bool ready);
            results[c.Kind] = score;
            anyReady |= ready;
            scopeReady |= ready && scope.Contains(c.Kind);
        }

        BaselineJustBecameReady = scopeReady && !_scopeWasReady;
        _scopeWasReady = scopeReady;
        _wasReady = anyReady;

        // Announce the epoch's outcome exactly once, ever — not once per launch.
        // (_wasReady resets on every restart, so without the persisted marker a
        // locked machine re-toasted its repaste verdict at every login.)
        if (BaselineJustBecameReady && Epoch > 0
            && _settings.GetInt(SettingsKeys.BaselineOutcomeReportedEpoch) != Epoch)
        {
            _settings.SetInt(SettingsKeys.BaselineOutcomeReportedEpoch, Epoch);
            if (EpochReason == "recalibrate")
                ReportRecalibrationComplete(nowUtc, mode);
            else
                ReportRepasteOutcome(nowUtc, mode);
        }

        _settings.SetTimestamp(SettingsKeys.LastSeenUtc, nowUtc); // heartbeat for dormancy detection
        lock (_gate) _latest = results;
        ScoresUpdated?.Invoke(results);
        return results;
    }

    /// <summary>Long-term drift/step analysis for one component against its frozen baseline.
    /// Only meaningful once locked (there is no stable reference before then) and only over
    /// data AFTER the lock (the learning weeks sit on baseline by construction and would
    /// flatten a real slope). Reads hour rollups, which are never pruned — so this can see
    /// months, even seasons, of history. Returns <see cref="TrendResult.None"/> when there
    /// isn't a locked baseline or enough post-lock weeks yet.</summary>
    public TrendResult ComputeTrend(ComponentKind kind, DateTimeOffset nowUtc)
    {
        int mode = ActiveMode;
        if (!kind.HasPaste() || LockFor(kind, mode) is not { } locked)
            return TrendResult.None;
        List<BaselineRow> baseline = _repo.GetBaseline(Epoch, mode).Where(r => r.Kind == kind).ToList();
        if (baseline.Count == 0)
            return TrendResult.None;
        string name = baseline[0].Name;
        IReadOnlyList<WeeklyLoadedCell> cells =
            _repo.GetWeeklyLoadedCells(kind, name, locked.ToUnixTimeSeconds(), nowUtc.ToUnixTimeSeconds(), mode);
        return TrendAnalyzer.Analyze(TrendAnalyzer.BuildWeekly(cells, baseline));
    }

    /// <summary>The payoff moment: the post-repaste baseline just locked, so DeltaT
    /// can tell the user — fairly — what the fresh paste actually did. Compares the
    /// two epochs' baselines like-for-like (same load bucket + ambient band,
    /// fan-normalized) via <see cref="BaselineComparer"/>, so a repaste that made
    /// things *worse* is called out just as clearly as one that helped. The verdict
    /// is stashed for the remarks layer to surface as a remark (and a toast when the
    /// news is bad).</summary>
    private void ReportRepasteOutcome(DateTimeOffset nowUtc, int mode)
    {
        IReadOnlyList<BaselineRow> before = _repo.GetBaseline(Epoch - 1, mode);
        IReadOnlyList<BaselineRow> after = _repo.GetBaseline(Epoch, mode);

        var perComponent = new List<(ComponentKind Kind, BaselineComparison Cmp)>();
        // Only what this epoch actually reset: a component carried through unchanged would
        // otherwise compare against a copy of itself and report a meaningless "unchanged".
        foreach (ComponentKind kind in EpochKinds)
        {
            BaselineComparison cmp = BaselineComparer.Compare(before, after, kind);
            if (cmp.Verdict != RepasteVerdict.Inconclusive)
                perComponent.Add((kind, cmp));
        }

        RepasteReport report = BuildRepasteReport(perComponent);
        lock (_gate) _pendingRepasteReport = report;
    }

    private static RepasteReport BuildRepasteReport(IReadOnlyList<(ComponentKind Kind, BaselineComparison Cmp)> parts)
    {
        if (parts.Count == 0)
            return new RepasteReport(RepasteVerdict.Inconclusive,
                "Repaste logged, but there hasn't been enough comparable load yet to judge it. Run something demanding and DeltaT will report the before/after.");

        bool fanCorrected = parts.Any(p => p.Cmp.FanCorrected);
        string corrNote = fanCorrected ? "weather- and fan-corrected" : "weather-corrected";

        // Overall verdict: any regression wins (it's the news that matters most),
        // then any improvement, otherwise it barely moved.
        if (parts.Any(p => p.Cmp.Verdict == RepasteVerdict.Worse))
        {
            string worse = Join(parts.Where(p => p.Cmp.Verdict == RepasteVerdict.Worse),
                p => $"{p.Kind.Label()} {p.Cmp.WeightedDeltaChangeC:0.#}° hotter");
            return new RepasteReport(RepasteVerdict.Worse,
                $"Repaste verdict: {worse} under load versus the old paste, {corrNote}. That usually means an air bubble, too little or too much paste, or an uneven mount. Worth pulling the cooler and redoing it before the numbers settle in as the new normal.");
        }

        if (parts.Any(p => p.Cmp.Verdict == RepasteVerdict.Improved))
        {
            string gains = Join(parts.Where(p => p.Cmp.Verdict == RepasteVerdict.Improved),
                p => $"{p.Kind.Label()} −{Math.Abs(p.Cmp.WeightedDeltaChangeC):0.#}°");
            return new RepasteReport(RepasteVerdict.Improved,
                $"Repaste verdict is in: {gains} under load versus the old paste, {corrNote}. Money well spent.");
        }

        return new RepasteReport(RepasteVerdict.Unchanged,
            $"Repaste verdict: temperatures barely moved versus the old paste ({corrNote}). Either the old paste was still fine, or the mount deserves a second look.");
    }

    private static string Join<T>(IEnumerable<T> items, Func<T, string> fmt) => string.Join(", ", items.Select(fmt));

    /// <summary>A recalibration (not a repaste) finished relearning from scratch — the
    /// new data did NOT match the old baseline (else it would have been adopted), so
    /// tell the user what actually moved when the comparison is conclusive. That
    /// difference is the answer they recalibrated to get.</summary>
    private void ReportRecalibrationComplete(DateTimeOffset nowUtc, int mode)
    {
        var changes = new List<string>();
        IReadOnlyList<BaselineRow> before = _repo.GetBaseline(Epoch - 1, mode);
        IReadOnlyList<BaselineRow> after = _repo.GetBaseline(Epoch, mode);
        foreach (ComponentKind kind in EpochKinds)
        {
            BaselineComparison cmp = BaselineComparer.Compare(before, after, kind);
            if (cmp.Verdict == RepasteVerdict.Improved)
                changes.Add($"{kind.Label()} now runs {Math.Abs(cmp.WeightedDeltaChangeC):0.#}° cooler than the retired reference");
            else if (cmp.Verdict == RepasteVerdict.Worse)
                changes.Add($"{kind.Label()} now runs {cmp.WeightedDeltaChangeC:0.#}° hotter than the retired reference");
        }
        string comparison = changes.Count > 0
            ? $" Versus the old baseline (weather- and fan-corrected): {string.Join(", ", changes)}."
            : "";
        _repo.InsertEvent(nowUtc.ToUnixTimeSeconds(), "remark", null, null, 1,
            $"Recalibration complete for {DescribeScope(EpochKinds)}. A fresh baseline is locked in and scoring is back on solid ground.{comparison}", null, mode);
    }

    private ComponentScore ScoreComponent(
        ComponentReading c, DateTimeOffset epochStart, DateTimeOffset nowUtc, int mode, out bool ready)
    {
        DateTimeOffset? locked = LockFor(c.Kind, mode);
        CalibrationState cal = AssessWindow(c, epochStart, locked, nowUtc, mode, out var baselineStats, out long learningEndTs);

        // Self-heal: a lock whose own learning window doesn't assess ready was never
        // earned by a confidence pass — it's a freeze left behind by the old backfill
        // bug (or an interrupted upgrade), and it would pin calibration at 0% forever.
        // Only heal what can be judged fairly: an earned lock is trusted outright, and a
        // lock too old to still have its learning minutes (pruned at 90 days) is only
        // healed when its stored baseline never learned a loaded cell — a reference that
        // can't score paste anyway.
        if (locked is not null && !cal.Ready && !LockEarned(c.Kind, mode) && ShouldUnfreeze(c, locked.Value, nowUtc, mode))
        {
            ClearLock(c.Kind, mode);
            _repo.DeleteBaseline(Epoch, c.Kind, c.Name, mode);
            if (_unfreezeLogged.Add((c.Kind, mode)))
            {
                _repo.InsertEvent(nowUtc.ToUnixTimeSeconds(), "system", c.Kind.ToString(), c.Name, 1,
                    $"Calibration self-heal: {c.Kind.Label()} baseline learning had been frozen prematurely by an earlier version. Learning resumed with all of this epoch's data.", null, mode);
            }
            locked = null;
            cal = AssessWindow(c, epochStart, null, nowUtc, mode, out baselineStats, out learningEndTs);
        }

        // A pre-marker legit lock that still assesses ready earns its marker now, so it
        // stays trusted even after its learning minutes age out of retention.
        if (locked is not null && cal.Ready && !LockEarned(c.Kind, mode))
            _settings.SetBool(EarnedKey(c.Kind, mode), true);

        // The moment confidence first crosses the bar, freeze this component's learning
        // window so the trusted reference never drifts over newer (possibly degraded) data.
        bool justLocked = false;
        if (locked is null && cal.Ready)
        {
            SetLock(c.Kind, nowUtc, earned: true, mode);
            locked = nowUtc;
            justLocked = true;
        }
        // Smart recalibration: relearning is verification, not amnesia. As soon as the
        // new epoch has enough comparable loaded data, it is compared like-for-like
        // (same bucket + ambient band, fan-normalized) against the retired baseline —
        // however old that is. If the machine behaves exactly as it used to, the old
        // reference still describes it: adopt it wholesale and lock now, instead of
        // making the user re-earn a baseline nothing invalidated. If behavior moved,
        // learning continues — that difference is what the recalibrate was for.
        else if (locked is null && Epoch > 0 && EpochReason == "recalibrate"
                 && TryAdoptPreviousBaseline(c, cal, nowUtc, mode))
        {
            locked = nowUtc;
        }

        // A surviving lock IS readiness: the lock is the durable record that confidence
        // was earned. Re-deriving readiness from the window every pass would flip a
        // years-old locked machine back to "calibrating" the day its learning minutes
        // aged out of retention.
        ready = locked is not null;
        long epochStartTs = epochStart.ToUnixTimeSeconds();
        long nowTs = nowUtc.ToUnixTimeSeconds();

        // The meter shows the smoothed, evidence-driven progress — not raw Confidence,
        // which is gated and steps (sits at 0, then teleports). Readiness/lock above still
        // keys off cal.Ready, so this only changes what the user watches, never when it locks.
        // Ratcheted per component+epoch: the underlying confidence legitimately dips when a
        // new session reveals variance (that's the statistics working), but a meter falling
        // 76% → 58% reads as the app losing its homework. Display never regresses; the lock
        // still waits for real confidence.
        double progress = RatchetMeter(c.Kind, cal.DisplayProgress, mode);
        double? soakBaseline = _repo.GetAverageSoakRate(c.Kind, epochStartTs, learningEndTs, mode);

        // Recent pool: a rolling 7 days, floored at epoch start so it never reaches back
        // across a repaste/recalibrate into the previous paste's minutes. It deliberately
        // is NOT floored at the lock instant: doing that emptied the window at the very
        // moment a baseline locked (learningEndTs == now on that pass), so a component that
        // had been showing a real provisional score — including a genuine "peaks at the
        // silicon wall" finding — collapsed to WAITING with a falsely-reassuring headroom
        // the instant it locked, and stayed there for as long as no fresh load arrived.
        // Flooring at epoch start instead gives a smooth crossfade: right after a lock the
        // window overlaps the frozen learning window (the same conservative, biased-toward-
        // on-baseline overlap the provisional path already uses, so the score carries over
        // continuously), and once 7 days of post-lock data exist the weekAgo floor takes
        // over and "recent" is post-lock only, as drift detection needs.
        long weekAgo = nowTs - (long)TimeSpan.FromDays(7).TotalSeconds;
        long recentFromTs = locked is not null ? Math.Max(epochStartTs, weekAgo) : weekAgo;
        var recentStats = FilterForScoring(_repo.GetBucketStats(c.Kind, c.Name, recentFromTs, nowTs, mode: mode));
        double recentHours = Math.Max(1, (nowTs - recentFromTs) / 3600.0);

        bool scoreShownBefore = _settings.GetInt(ScoreShownKey(c.Kind, mode)) == Epoch;

        var input = new ScoreInput(
            c.Kind, c.Name,
            Recent: recentStats.Select(s => new RecentBucketObs(
                s.Bucket, s.Band, s.Minutes, s.DeltaAvg, s.TempAvg, s.TempMax, s.FanAvg, s.ThrottleCount, s.GapAvg, s.PowerAvg, s.CoPowerAvg)).ToList(),
            Baseline: BuildBaseline(c, epochStartTs, learningEndTs, nowTs, locked is not null && !justLocked, baselineStats, soakBaseline, nowUtc, mode),
            RecentWindowHours: recentHours,
            ThrottleEvents: _repo.CountEvents("throttle", c.Kind, recentFromTs, nowTs, mode),
            SoakRateRecent: _repo.GetAverageSoakRate(c.Kind, recentFromTs, nowTs, mode),
            SoakRateBaseline: soakBaseline,
            CooldownRateRecent: _repo.GetAverageCooldownRate(c.Kind, recentFromTs, nowTs, mode),
            CooldownRateBaseline: _repo.GetAverageCooldownRate(c.Kind, epochStartTs, learningEndTs, mode),
            LimitC: c.ThrottleLimitC,
            Profile: c.Kind == ComponentKind.Cpu ? _profile.Cpu : _profile.Gpu,
            BaselineReady: ready,
            CalibrationProgress: progress,
            BaselineStale: BaselineStale,
            DormantDays: DormantDays,
            CalibrationConstraint: cal.Constraint,
            CalibrationDataConfidence: cal.DataConfidence,
            ProvisionalEverShown: scoreShownBefore,
            ConcernOverrideC: ConcernOverride(c.Kind),
            HeadroomWarnings: _settings.GetBool(SettingsKeys.HeadroomWarnings, true),
            CpuThermallyPowerConstrained: IsThermallyPowerConstrained(c));

        ComponentScore score = ScoringEngine.Score(input, _fmtTemp) with
        {
            OverlapsLearningWindow = locked is not null && recentFromTs < learningEndTs
        };
        // Once a provisional number has been shown, remember it: the confidence floor
        // is an entry gate, not a hold requirement (see ScoringEngine), so the score
        // keeps updating live instead of vanishing when a noisy session dips confidence.
        if (score.Provisional && !scoreShownBefore)
            _settings.SetInt(ScoreShownKey(c.Kind, mode), Epoch);
        return score;
    }

    /// <summary>Fraction of the configured PL2 below which package power is "meaningfully
    /// short" of the budget. A CPU drawing under this while its thermal limiter asserts is
    /// being held back by heat, not by its power configuration.</summary>
    private const double PowerDeficitFraction = 0.85;

    /// <summary>Intel-only: is this CPU confirmed to be thermally pinned below its own PL2
    /// right now? Requires the thermal/PROCHOT limiter to be asserting AND package power to
    /// sit meaningfully below the configured PL2 under load. A by-design deficit (boost off, a
    /// power/current limiter) does NOT assert the thermal bit, so it never trips this.</summary>
    private static bool IsThermallyPowerConstrained(ComponentReading c) =>
        c.Kind == ComponentKind.Cpu
        && c.PowerLimit is { ThermalActive: true, Pl2W: { } pl2 } && pl2 > 0
        && c.PowerW is { } w && w < pl2 * PowerDeficitFraction
        && c.LoadPercent is { } load && load >= 40;

    /// <summary>User's sustained-temperature concern override for a component, if set.</summary>
    private double? ConcernOverride(ComponentKind kind) => kind == ComponentKind.Cpu
        ? _settings.GetDouble(SettingsKeys.ConcernOverrideCpuC)
        : _settings.GetDouble(SettingsKeys.ConcernOverrideGpuC);

    private static string ScoreShownKey(ComponentKind kind, int mode) => $"{SettingsKeys.BaselineScoreShown}.{kind}{ModeSuffix(mode)}";

    /// <summary>Displayed calibration progress never regresses within an epoch: returns
    /// the high-water mark of what this component's meter has already shown, persisting
    /// new peaks. A new epoch (repaste/recalibrate) starts the ratchet fresh.</summary>
    private double RatchetMeter(ComponentKind kind, double current, int mode)
    {
        string key = $"{SettingsKeys.BaselineMeterPeak}.{kind}{ModeSuffix(mode)}";
        double peak = 0;
        if (_settings.Get(key) is { } stored)
        {
            int sep = stored.IndexOf(':');
            if (sep > 0
                && int.TryParse(stored[..sep], out int epoch) && epoch == Epoch
                && double.TryParse(stored[(sep + 1)..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double p))
                peak = p;
        }
        if (current > peak + 0.0005)
        {
            _settings.Set(key, $"{Epoch}:{current.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
            return current;
        }
        return Math.Max(current, peak);
    }

    /// <summary>Readiness is a confidence judgement, not a timer: how precisely we know
    /// this machine's loaded normal (standard error of independent session means), gated
    /// by paste cure only when the epoch began with an actual repaste. Idle-only data
    /// never reaches confidence, so a lightly used machine honestly keeps learning
    /// instead of locking a hollow baseline.</summary>
    private CalibrationState AssessWindow(
        ComponentReading c, DateTimeOffset epochStart, DateTimeOffset? locked, DateTimeOffset nowUtc, int mode,
        out List<BucketStat> baselineStats, out long learningEndTs)
    {
        long epochStartTs = epochStart.ToUnixTimeSeconds();
        long nowTs = nowUtc.ToUnixTimeSeconds();
        // Grow the window until the baseline locks, then freeze it at the lock time.
        learningEndTs = Math.Min(locked?.ToUnixTimeSeconds() ?? nowTs, nowTs);
        long end = learningEndTs;

        // Baseline pool: learning window, AC power only, known ambient only, active mode only.
        baselineStats = FilterForScoring(_repo.GetBucketStats(c.Kind, c.Name, epochStartTs, end, mode: mode));

        int loadedSessions = _repo.CountLoadedSessions(
            c.Kind, c.Name, onAc: true, epochStartTs, end, BaselineBuilder.SessionGapSeconds, mode);

        // The readiness gate judges session means power-NORMALIZED, matching what the locked
        // scorer actually compares (like-for-like at one operating point, not raw ΔT). This stops
        // a machine's session-to-session wattage scatter from reading as un-lockable noise. The
        // correction is the same fitted response scoring uses, over the same cells the gate is
        // judging, so the gate and the scorer can never disagree about what "comparable" means.
        // The stored baseline SE (BaselineBuilder.Build) still uses the raw query — only
        // readiness changes here.
        ThermalResponse? response = BaselineBuilder.FitResponse(baselineStats);

        return BaselineBuilder.Assess(epochStart, nowUtc, baselineStats,
            (bucket, band) => _repo.GetSessionMeanDeltasPowerNormalized(
                c.Kind, c.Name, bucket, band, onAc: true, epochStartTs, end, BaselineBuilder.SessionGapSeconds,
                response, mode),
            loadedSessions,
            pasteIsFresh: EpochReason == "repaste");
    }

    /// <summary>Compare the recalibrating epoch's provisional cells against the previous
    /// epoch's stored baseline and, when they are statistically the same machine, carry
    /// the old reference over (all its buckets and bands) and lock. Guarded three ways:
    /// the comparer needs ≥30 matched loaded minutes, the weighted change must sit
    /// within the practical noise floor (not merely within a thin sample's wide error
    /// bars), and at least two independent loaded bouts must back the new data.</summary>
    private bool TryAdoptPreviousBaseline(ComponentReading c, CalibrationState cal, DateTimeOffset nowUtc, int mode)
    {
        if (cal.LoadedSessions < 2)
            return false;
        IReadOnlyList<BaselineRow> previous = _repo.GetBaseline(Epoch - 1, mode);
        if (previous.Count == 0)
            return false;
        List<BaselineRow> current = _repo.GetBaseline(Epoch, mode)
            .Where(r => r.Kind == c.Kind && r.Name == c.Name).ToList(); // provisional rows from earlier passes
        if (current.Count == 0)
            return false;

        BaselineComparison cmp = BaselineComparer.Compare(previous, current, c.Kind);
        if (cmp.Verdict != RepasteVerdict.Unchanged
            || Math.Abs(cmp.WeightedDeltaChangeC) > BaselineComparer.SignificantChangeC)
            return false;

        long nowTs = nowUtc.ToUnixTimeSeconds();
        _repo.UpsertBaseline(previous
            .Where(r => r.Kind == c.Kind)
            .Select(r => r with { Epoch = Epoch, Name = c.Name, Updated = nowTs })
            .ToList());
        SetLock(c.Kind, nowUtc, earned: true, mode);
        // The adoption IS this epoch's outcome — don't also announce "recalibration
        // complete" as if a from-scratch relearn had finished.
        _settings.SetInt(SettingsKeys.BaselineOutcomeReportedEpoch, Epoch);
        _repo.InsertEvent(nowTs, "remark", c.Kind.ToString(), c.Name, 1,
            $"Recalibration check: {c.Kind.Label()} behaves exactly like its old baseline at matching load and weather (fan-corrected, within {cmp.WeightedDeltaChangeC:+0.#;-0.#}°). The old reference carries over, so there's no point relearning what hasn't changed.", null, mode);
        return true;
    }

    private bool ShouldUnfreeze(ComponentReading c, DateTimeOffset locked, DateTimeOffset nowUtc, int mode)
    {
        if (nowUtc - locked < LockReassessableFor)
            return true; // the window's minutes still exist, and they say "not ready"
        // Too old to re-judge fairly: heal only a reference that never learned any
        // loaded cell — it can't score paste, so there is nothing to lose.
        return !_repo.GetBaseline(Epoch, mode).Any(r =>
            r.Kind == c.Kind && r.Name == c.Name && r.Bucket is LoadBucket.Heavy or LoadBucket.Medium or LoadBucket.Max);
    }

    private List<BaselineBucket> BuildBaseline(
        ComponentReading c, long fromTs, long lockedToTs, long nowTs, bool locked,
        IReadOnlyList<BucketStat> windowStats, double? soakAvg, DateTimeOffset nowUtc, int mode)
    {
        // Every built row is stamped with the active mode before it is stored, so the two
        // ambient-source regimes keep entirely separate baseline rows.
        List<BaselineRow> Build(IReadOnlyList<BucketStat> stats, long toTs) => BaselineBuilder.Build(
            Epoch, c.Kind, c.Name, stats,
            (bucket, band) => _repo.GetMinuteDeltas(c.Kind, c.Name, bucket, band, onAc: true, fromTs, toTs, mode),
            (bucket, band) => _repo.GetSessionMeanDeltas(c.Kind, c.Name, bucket, band, onAc: true, fromTs, toTs, BaselineBuilder.SessionGapSeconds, mode),
            soakAvg, nowUtc).Select(r => r with { Mode = mode }).ToList();

        List<BaselineRow> rows;
        if (!locked)
        {
            // Still learning (or locking on this very pass): rebuild the reference from
            // the learning window and persist it — at the lock transition this is the
            // write that makes the stored rows the durable reference from here on.
            rows = Build(windowStats, lockedToTs);
            _repo.UpsertBaseline(rows);
            PersistPowerSubcells(c, fromTs, lockedToTs, nowUtc, mode);
        }
        else
        {
            // Locked: the STORED rows are the reference. Rebuilding from raw aggregates
            // every pass silently evaporated the baseline once the learning window's
            // minutes aged past the 90-day retention — the score kept its verdict but
            // lost every cell it was judging against.
            rows = _repo.GetBaseline(Epoch, mode).Where(r => r.Kind == c.Kind && r.Name == c.Name).ToList();

            // Stored rows missing under a live lock (seeded store, lost table): repair
            // them from the frozen learning window while its minutes still exist. The
            // frozen window — not the whole epoch — so a degraded recent stretch can't
            // seep into the healthy reference.
            if (rows.Count == 0 && windowStats.Count > 0)
            {
                rows = Build(windowStats, lockedToTs);
                _repo.UpsertBaseline(rows);
                PersistPowerSubcells(c, fromTs, lockedToTs, nowUtc, mode);
            }

            // Keep the baseline honest about weather it meets after the lock: learn a
            // reference for any (bucket, band) the frozen window never saw, drawn from
            // the whole epoch. This is the proper cure for cross-band "Aging" — a winter
            // cold snap after a summer baseline gets its own like-for-like reference
            // instead of being judged against a warmer band. It never re-touches (and so
            // never relaxes) a cell that is already locked.
            if (nowTs > lockedToTs)
            {
                var known = rows.Select(r => (r.Bucket, r.Band)).ToHashSet();
                List<BucketStat> newBandStats = FilterForScoring(_repo.GetBucketStats(c.Kind, c.Name, fromTs, nowTs, mode: mode))
                    .Where(s => !known.Contains((s.Bucket, s.Band))).ToList();
                if (newBandStats.Count > 0)
                {
                    List<BaselineRow> newRows = Build(newBandStats, nowTs);
                    _repo.UpsertBaseline(newRows);
                    rows.AddRange(newRows);
                }
            }
        }
        var cells = rows.Select(r => new BaselineBucket(
            r.Bucket, r.Band, r.DeltaAvg, r.DeltaP95, r.FanAvg, r.Minutes, r.TempAvg, r.GapAvg, r.PowerAvg, CoPowerAvg: r.CoPowerAvg)).ToList();

        // Append the power-tagged sub-cells (multi-modal loaded buckets only) so scoring can match
        // a reading to its own power regime. They sit beside the blended cells; the scoring
        // rise/power match picks the nearest-power one, and every other consumer ignores them
        // (IsPowerSubcell). A bucket with no sub-cells is unchanged.
        foreach (BaselinePowerRow s in _repo.GetBaselinePower(Epoch, c.Kind, c.Name, mode))
            cells.Add(new BaselineBucket(s.Bucket, s.Band, s.DeltaAvg, null, s.FanAvg, s.Minutes,
                s.TempAvg, s.GapAvg, s.PowerAvg, IsPowerSubcell: true, CoPowerAvg: s.CoPowerAvg));
        return cells;
    }

    /// <summary>Rebuild and persist this component's power-tagged baseline sub-cells from the
    /// given window (the same window the blended baseline was built from), so they freeze with the
    /// lock. Passing an empty result clears stale sub-cells, so a bucket that stops being
    /// multi-modal falls back to its blended cell.</summary>
    private void PersistPowerSubcells(ComponentReading c, long fromTs, long toTs, DateTimeOffset nowUtc, int mode)
    {
        IReadOnlyList<PowerBandStat> pstats = _repo.GetPowerBandStats(c.Kind, c.Name, fromTs, toTs, BaselineBuilder.PowerBandWidthW, mode);
        List<BaselinePowerRow> sub = BaselineBuilder.BuildPowerSubcells(Epoch, c.Kind, c.Name, pstats, nowUtc)
            .Select(r => r with { Mode = mode }).ToList();
        _repo.UpsertBaselinePower(Epoch, c.Kind, c.Name, sub, mode);
    }

    /// <summary>Paste scoring only trusts samples on AC power with known ambient —
    /// battery power limits and unknown weather both make deltas incomparable.</summary>
    private static List<BucketStat> FilterForScoring(IReadOnlyList<BucketStat> stats) =>
        stats.Where(s => s.OnAc && s.Band >= 0).ToList();

    /// <summary>User repasted: bump the epoch, restart learning, log the event.
    /// A few days later the before/after comparison lives in the events + baselines.
    ///
    /// <para><paramref name="kinds"/> names what was actually repasted (null = everything).
    /// Repasting a laptop CPU without touching the GPU is the common case, and the two
    /// baselines are independent, so only the named ones relearn.</para></summary>
    public void RegisterRepaste(DateTimeOffset nowUtc, string? note = null, IReadOnlyList<ComponentKind>? kinds = null)
    {
        IReadOnlyList<ComponentKind> scope = NormalizeScope(kinds);
        StartNewEpoch(nowUtc, "repaste", scope);
        string what = DescribeScope(scope);
        _repo.InsertEvent(nowUtc.ToUnixTimeSeconds(), "repaste", null, null, 1,
            string.IsNullOrWhiteSpace(note)
                ? $"Thermal paste replaced ({what}). New baseline learning started."
                : $"Thermal paste replaced ({what}): {note}",
            null, ActiveMode);
        Compute(nowUtc);
    }

    /// <summary>Falls back to every pasted component, and never returns something empty or
    /// containing a component this machine does not score.</summary>
    private static IReadOnlyList<ComponentKind> NormalizeScope(IReadOnlyList<ComponentKind>? kinds)
    {
        if (kinds is null)
            return PastedKinds;
        var scoped = kinds.Where(k => PastedKinds.Contains(k)).Distinct().ToList();
        return scoped.Count > 0 ? scoped : PastedKinds;
    }

    private static string DescribeScope(IReadOnlyList<ComponentKind> kinds) =>
        kinds.Count >= PastedKinds.Length ? "CPU and GPU" : string.Join(" and ", kinds.Select(k => k.Label()));

    /// <summary>User accepted DeltaT's "your baseline is stale" prompt (or hit the
    /// button out of doubt): start a verification epoch. History and trends are never
    /// touched. The new data is checked against the old baseline as it arrives — if
    /// the machine still behaves identically, the old reference is adopted back
    /// (see <see cref="TryAdoptPreviousBaseline"/>); only genuine change relearns.</summary>
    public void Recalibrate(DateTimeOffset nowUtc, string? note = null, IReadOnlyList<ComponentKind>? kinds = null)
    {
        IReadOnlyList<ComponentKind> scope = NormalizeScope(kinds);
        StartNewEpoch(nowUtc, "recalibrate", scope);
        string what = DescribeScope(scope);
        _repo.InsertEvent(nowUtc.ToUnixTimeSeconds(), "recalibrate", null, null, 1,
            string.IsNullOrWhiteSpace(note)
                ? $"Baseline recalibration started for {what}. DeltaT will verify the machine against its old baseline under real load, keep it if nothing changed, and relearn only what did. History and trends stay put."
                : $"Baseline recalibration started for {what}: {note}",
            null, ActiveMode);
        Compute(nowUtc);
    }

    /// <summary>Starts a new epoch for <paramref name="kinds"/> only. Components outside that
    /// set keep their lock, their learned rows (carried into the new epoch) and their own
    /// earlier window start, so scoping a repaste to the CPU leaves the GPU's score untouched
    /// and running rather than knocking it back into calibration.</summary>
    private void StartNewEpoch(DateTimeOffset nowUtc, string reason, IReadOnlyList<ComponentKind> kinds)
    {
        int previousEpoch = Epoch;
        int newEpoch = previousEpoch + 1;
        // Read every untouched component's window floor BEFORE the machine-wide epoch start
        // moves to now. EpochStartFor falls back to the machine-wide value when a component
        // has no floor of its own (the usual case: nothing has ever been scoped on this
        // machine), so resolving it afterwards handed the untouched component a floor of
        // "now": its learning window and its recent window both emptied, and a CPU sitting on
        // a locked 100 dropped to WAITING the moment its neighbour's GPU was recalibrated.
        var carriedStart = PastedKinds
            .Where(k => !kinds.Contains(k))
            .ToDictionary(k => k, EpochStartFor);

        _settings.SetInt(SettingsKeys.BaselineEpoch, newEpoch);
        _settings.SetTimestamp(SettingsKeys.BaselineEpochStart, nowUtc);
        _settings.Set(SettingsKeys.BaselineEpochReason, reason);
        _settings.Set(SettingsKeys.BaselineEpochKinds, string.Join(",", kinds));

        foreach (ComponentKind kind in PastedKinds)
        {
            if (kinds.Contains(kind))
            {
                // A repaste or recalibrate is a physical change to the machine that BOTH
                // ambient-source modes must relearn against, so clear every mode's lock, not
                // just the active one. ClearLock also hands the legacy shared lock down to the
                // components that are keeping theirs, so scoping can't silently unlock them.
                foreach (int mode in AllModes)
                    ClearLock(kind, mode);
                _settings.SetTimestamp($"{SettingsKeys.BaselineEpochStart}.{kind}", nowUtc);
            }
            else
            {
                // Untouched: its reference must survive the epoch bump, since scoring only ever
                // reads the current epoch's rows.
                _repo.CarryBaselineForward(previousEpoch, newEpoch, kind);
                _settings.SetTimestamp($"{SettingsKeys.BaselineEpochStart}.{kind}", carriedStart[kind]);
            }
        }

        _wasReady = false;
        _scopeWasReady = false;
        BaselineStale = false; // a fresh learning window supersedes the stale one
        DormantDays = 0;
    }
}

/// <summary>A just-computed repaste verdict, handed to the remarks layer to surface
/// once through the normal remark → toast pipe.</summary>
public sealed record RepasteReport(RepasteVerdict Verdict, string Text);
