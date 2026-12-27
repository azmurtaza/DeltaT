namespace DeltaT.Core.Updates;

/// <summary>One highlight in a release's what's-new popup: a short bold title and a
/// plain-English line on why it matters. Keep the voice the release notes use.</summary>
public sealed record WhatsNewItem(string Title, string Body);

/// <summary>The curated highlights for one release, shown once when a user upgrades INTO it.</summary>
public sealed record WhatsNewRelease(Version Version, string Intro, IReadOnlyList<WhatsNewItem> Items);

/// <summary>The static, per-release what's-new copy. Add one entry each release you want to
/// announce on upgrade, keyed to the exact <c>Major.Minor.Build</c> you ship in
/// <c>DeltaT.App.csproj</c> &lt;Version&gt;. A release with no entry here simply shows no
/// popup (the version is still recorded, so nothing pops later). This is deliberately data,
/// not logic, so updating it each release is a one-line edit.</summary>
public static class WhatsNewNotes
{
    public static readonly IReadOnlyList<WhatsNewRelease> Releases = new[]
    {
        // NOTE: bump this Version to match the shipped <Version> when these features release.
        // Style: this is a technical app, so cover EVERY new thing in real detail (see the
        // "What's-new content" rule in CLAUDE.md). One item per genuinely new capability, each
        // body explaining what it does, how it works, and why it matters. No "a few small changes".
        new WhatsNewRelease(new Version(2, 6, 5),
            "Help improve DeltaT's temperature predictions. Joining the thermal study is optional. Skipping keeps every feature.",
            new WhatsNewItem[]
            {
                new("Two reports, only with permission", "Open Thermal Study to review the data. Agreeing sends one sample from existing history immediately and a second automatically after 30 days. Closing this invitation sends nothing."),
                new("Change your mind", "Cancel the follow-up in Settings under Community. No further reports are scheduled after the second one."),
                new("GitHub Issues", "Use Settings to open a public GitHub issue for a bug or idea. This replaces the retired feedback form. Keep thermal reports private.")
            }),
        new WhatsNewRelease(new Version(2, 6, 0),
            "Why does the CPU score say 85 when every subsystem reads 100? The dashboard now shows where each point went. You can also go back to a temperature spike and see the clock speed recorded at the time.",
            new WhatsNewItem[]
            {
                new("New: see how the score adds up",
                    "Points lost shows the main deduction for each chip. Hover for the full list. An overall score can drop because the chip cooled more slowly or ran hotter even when there is too little evidence to blame a particular part. The scoring formula stays the same."),
                new("New: compare readings with your baseline",
                    "When DeltaT has a matching baseline, Readings shows temperature rise, power and fan speed side by side with your usual values. The white centre mark is your baseline. Steel lowers the adjusted temperature difference and amber raises it. Hover over the comparison to see the calculation."),
                new("New: Why this score? and Evidence",
                    "Open Why on the dashboard to see each deduction and its share of the points lost. Evidence shows how much time matched your baseline, how much was under load and how often the chip hit its thermal limit. If most readings were idle, try another similar workload to see whether the change persists."),
                new("Changed: early scores are marked as estimates",
                    "Even a 100 can change while DeltaT learns. Each chip shows its own confidence. After calibration, DeltaT tells you when recent readings still overlap the learning period or when it has little recent time under load."),
                new("New: recorded CPU and GPU clocks",
                    "Hover over the 24H graph in Trends to see the nearest recorded MHz reading in that minute and its time. Longer ranges show hourly averages. Clock history starts with this update. Earlier temperatures and power readings stay available, with dashes for missing clocks."),
                new("Fixed: missing fastest-core readings",
                    "DeltaT now recognises P-Core and E-Core clock sensors on hybrid Intel CPUs. The dashboard shows the fastest reported core and GPU graphics clock in MHz. Trends highlights the live speed separately and follows your latest selection if you switch tabs while a graph loads."),
                new("New: choose which temperatures to monitor",
                    "Settings > Monitoring has separate switches for SSD and RAM. Turn one off to hide that row and stop its live temperature readings. You can turn it back on without restarting DeltaT or losing saved readings."),
                new("Changed: battery health and device wear",
                    "When battery temperature is unavailable, the dashboard can show remaining battery health and cycle count where supported. DeltaT keeps the first valid battery and SSD wear readings for the session. An SSD can still supply wear at startup with live temperature monitoring off."),
            }),
        new WhatsNewRelease(new Version(2, 4, 0),
            "Every change here came from a user report: cooling setups for anyone using a cooler pad, memory temperature, a CPU that would never finish calibrating, a GPU stress test that only worked part of the card, and a failed update that could leave the app restarting in a loop.",
            new WhatsNewItem[]
            {
                // --- New features ---
                new("New: cooling setups, for anyone using a cooler pad",
                    "DeltaT cannot see airflow it has no sensor for, so turning a cooler pad down just looks like your machine running hotter, which is also what failing paste looks like. Name each arrangement you actually use in Settings, and DeltaT learns a separate normal for each one. Switching is instant, from Settings or the tray icon, and nothing is relearned or thrown away."),

                new("New: memory temperature",
                    "The RAM card now shows a temperature alongside usage, charted and kept in history like the SSD and battery. It comes from the thermal sensor on the modules themselves, so machines whose memory does not expose one keep showing usage only, with no temperature rather than a made-up number."),

                // --- Fixes ---
                new("Fixed: a CPU that would never finish calibrating, while the GPU beside it locked in days",
                    "The check that decides when DeltaT knows your machine well enough was correcting for wattage the old way, by scaling the temperature rise, which inside one load level added session-to-session noise instead of removing it. It hit CPUs specifically, because a graphics card under load sits near its power limit while a laptop CPU's power swings as boost steps in and out. It now corrects power the same way the score does, and the meter no longer has a dead spot at 80% where it sat frozen while calibration was genuinely progressing."),

                new("Fixed: the fingerprint test suggested it would speed up calibration",
                    "It does not, and the page said otherwise, so people ran it repeatedly and watched nothing happen. The fingerprint is a measurement you compare month to month, deliberately kept out of the learned baseline. When calibration is waiting on a medium or heavy load, DeltaT now points you at the calibration workout, which holds exactly those loads and does count."),

                new("Fixed: DeltaT's own stress test was being learned as if it were normal use",
                    "The stress test is a measuring tool, not something your machine actually does, but its minutes were going into the learned history. On a machine that had not gamed recently it became the only full-load reading DeltaT had, so the power column could report your card drawing under its own baseline. Those minutes are now excluded. The run still shows on the charts and in fingerprint history as before."),

                new("Fixed: the GPU stress test now works the whole card, not just its maths units",
                    "The test left the memory system idle and paused between batches of work, reaching about 120 W on a 140 W card where FurMark reaches 139 W. It now streams memory alongside the arithmetic and keeps work queued so the card never sits waiting. Individual batches are unchanged in length, so this is no closer to the Windows graphics watchdog than before."),

                new("Fixed: an update that could not install no longer restarts the app forever",
                    "If a setup could not run, because antivirus blocked it or the administrator prompt went unanswered, the app was reopened, saw the same update, and started over indefinitely. DeltaT now remembers what it has already tried: it gives the update one more attempt, then tells you once that it needs installing by hand and leaves you alone until a newer release appears. Check for updates in Settings always works regardless."),

                new("Fixed: switching cooling setup now takes effect the moment you click it",
                    "The switch itself was always instant underneath, but the button could hang for a moment and the dashboard carried on showing the setup you had just left until the next scoring pass, up to five minutes later. The score is now recalculated against the new setup straight away."),

                new("Fixed: the power column now says '--' instead of guessing from an idle machine",
                    "It was reading from every load level including idle, where a chip draws about the same whatever its configuration, so a week with no real load could still show a confident percentage. It now reports a number only when there has been genuine load to measure."),

                new("Fixed: the empty space at the bottom of Settings",
                    "The two columns were uneven, leaving a large blank area under the left one. The Support DeltaT card now sits there, so the page ends level."),
            }),
        new WhatsNewRelease(new Version(2, 3, 0),
            "This release rebuilds the thermal diagnosis panel to show the readings behind its verdict, fixes calibration getting stuck at 80%, lets a repaste reset just the CPU or just the GPU, adds a RAM usage card, and adds an Intel power-budget reading that tells a machine held back by heat from one simply set to run cooler.",
            new WhatsNewItem[]
            {
                // --- New features ---
                new("New: the thermal diagnosis panel now shows its working",
                    "The top of the dashboard used to assert a verdict and keep the evidence in tooltips. It now leads with what the verdict was actually measured from: how many hours of load, up to which load level, in which weather band, over which window. Each readout underneath carries the raw pair it came from, so the temperature difference reads '43.4° vs 36.9°' rather than a bare '+10.8°' you have to take on trust, the power correction shows the two wattages, and the fan correction shows the two fan speeds. A power readout is now always present, saying MATCHED with its watts when the machine drew what its baseline was learned at, instead of going silent. And when a component has been hitting its thermal limit, the count of those hits appears as its own reading rather than only inside a tooltip."),
                new("New: the readout row pages sideways instead of being cut off",
                    "The row of readings grows when the machine throttles or is still calibrating, so on a smaller window it can run past the edge. It now stays on one line and pages one reading at a time with a pair of arrows, with a fade at the cut edge so a paged-off reading never looks like a missing one. Maximize the window and everything fits, with the arrows hidden."),
                new("New: a component still calibrating gets its own readout",
                    "The CPU and GPU lock their baselines independently, so one can be scoring while the other is still learning. That used to be a sentence tucked under the other component's verdict. It is now its own strip with the component named, a confidence meter, the percentage, and the specific load and weather it still needs."),
                new("New: repaste or recalibrate one component, not both",
                    "Repasting a laptop CPU without touching the GPU is the normal case, but DeltaT used to reset both baselines, throwing away days of learning for no reason. Both buttons now ask whether it was the CPU, the GPU, or both. Whatever you leave out keeps its baseline, its score and its verdict untouched."),
                new("New: Intel power-budget reading tells heat apart from a power setting",
                    "On Intel CPUs, DeltaT now reads the chip's configured power budget (PL1 and PL2) and which limit is actually holding it back. That answers what temperature alone cannot: is cooling the ceiling, or is the machine deliberately set to run cooler? A machine only counts as thermally constrained when the chip itself says heat is the active limit, so a boost-off or quiet-power-plan setup is never mistaken for a fault. Shown on the Device page under Silicon limits, and the fingerprint test now gives a day-one verdict with no baseline needed. Intel only for now."),
                new("New: RAM usage card",
                    "The dashboard now shows memory usage between the SSD and the battery, with used and total gigabytes and its own icon. It is a live readout only. Memory has no thermal paste, so it is never scored."),
                new("New: calibration tells you what it is waiting for",
                    "While calibrating, DeltaT now names the specific load and weather it still needs more of, and how close that reading is to being tight enough, instead of a vague 'a few more sessions'."),
                new("New: the fingerprint test no longer locks up the app",
                    "The fingerprint window used to hold the rest of DeltaT hostage for the two to four minutes it ran. It is now an ordinary window: leave it open and keep using the app. Pressing the button again brings the running test to the front instead of starting a second one."),
                new("New: your contact details are remembered on feedback reports",
                    "Fill in an email or handle on a bug report or idea and DeltaT keeps it for the next one. It stays on your machine and is only sent with a report you choose to send."),

                // --- Fixes ---
                new("Fixed: a machine running at its own baseline could still be told its paste was failing",
                    "This is the biggest correctness fix in the release. DeltaT compares a temperature rise against the wattage it was measured at, because a chip drawing fewer watts runs cooler for reasons that have nothing to do with its paste. It did that by scaling the rise by the ratio of the two wattages, which quietly assumes the whole rise is produced by that chip's own power. It is not. A large part of any rise is the room sitting above the outdoor temperature DeltaT scores against, plus board and VRM heat, plus, on a laptop, the heat coming from the neighbouring chip through the shared heatpipes. Scaling the rise scaled all of that too. On a real machine running with CPU boost switched off while gaming, the measured rise was 30.0° against a learned baseline of 30.0°, identical, and the score still read 55 with the paste meter at 0. DeltaT now learns how this machine's rise actually answers power, from its own baseline cells, and moves the reference to the operating point the reading was taken at instead of stretching the reading. Fitted against 18,948 minutes of real history, the old assumption predicted worse than simply guessing the average; the new one is a genuine fit. It also removes a hard edge where a reading at 1.95 times the baseline wattage was corrected in full and one at 2.01 times was thrown away entirely."),
                new("Fixed: the GPU's heat no longer counts against the CPU's paste, or the other way round",
                    "CPU and GPU in a laptop share one heatpipe stack, so a loaded GPU raises the CPU's temperature without the CPU drawing a single extra watt. Measured on the development machine, holding CPU power steady, the CPU's rise still climbed 22.1° to 30.6° as the GPU went from 5 W to 35 W. DeltaT now records what the other chip was drawing alongside every reading and accounts for it, so a gaming session cannot read as the CPU's paste degrading. The same mistake ran in reverse: it could hide real degradation behind a neighbour that happened to be quiet."),
                new("Fixed: fans were judged against one chip's watts instead of the whole cooling module",
                    "One fan curve serves both chips and follows whichever is hotter. DeltaT used to expect the fan to slow down in proportion to a single chip's power, so a CPU with boost turned off next to a busy GPU looked like it had fans spinning faster than its wattage justified, which was read as extra airflow flattering the reading and added several degrees of imaginary excess. Fan speed is now judged against total heat through the module, which matches the measurements far better. The reason line could also contradict itself, reporting 'fans averaged 3672 rpm against a 3663 rpm baseline' and then calling that extra airflow."),
                new("Fixed: recalibrating one component stopped the other from scoring",
                    "Recalibrating just the GPU (or just the CPU) dropped the other one to 'waiting for a comparable load', even when it had been sitting on a locked, healthy score. Its baseline was never actually lost: the reset moved the start of its measuring window forward to that moment, so it had nothing on either side of the comparison to work with and had to wait for a fresh session. The untouched component now keeps the window start it already had, and carries on scoring without a pause. This applies to both buttons, scoped either way."),
                new("Fixed: calibration stuck at 80%",
                    "Two causes, both fixed. A load bucket the machine visited only once counted as heavily as one backed by weeks of data, so a single thin reading could hold a well-learned baseline below the finish line forever; readings are now weighted by how much evidence backs them. And the confidence check compared raw temperatures, which made a GPU's game-to-game wattage swings look like noise; it now compares them adjusted for power draw, the same way the score already did. A stable machine now locks in about three sessions."),
                new("Fixed: the RAM card was missing or blank on some machines",
                    "The memory card could fail to appear at all, or show the Windows pagefile instead of your actual RAM, depending on how the sensor library named its readings on that machine. DeltaT now identifies physical RAM by measuring it against what Windows reports installed, and falls back to asking Windows directly if the sensor library offers nothing usable. That last path needs no driver and no admin rights, so the card now works on every machine."),
                new("Fixed: the headline verdict is now colored, and stops naming one chip when both agree",
                    "The big verdict line was plain white, which made 'Excellent' look as urgent as 'Degraded'. It now carries the health dials' color, green through red. It also used to name whichever chip scored worse, so a healthy machine read 'GPU: Excellent' and left you wondering if the CPU was checked at all. It now names a component only when that is the actual information."),

                // --- Notes ---
                new("Note: on a laptop, the paste fix gets better once your baseline relearns",
                    "The two fixes above that account for the neighbouring chip's heat need a reading DeltaT was not recording before this version: what the other chip was drawing at the same moment. Your existing history does not have it, so on a laptop where the CPU and GPU share heatpipes those fixes work only partly until enough new data builds up. Nothing is lost and nothing is required of you. The score is already better than it was and improves on its own over the following days. If your score has been reading low and you are confident your cooling is fine, Recalibrate under Settings rebuilds the reference straight away with the new readings, and your history, trends and repaste log are kept either way. Desktops and single-chip machines are unaffected, since there is no neighbour sharing the cooler."),
            }),
        new WhatsNewRelease(new Version(2, 2, 1),
            "This release brings fan speed readings to Lenovo Legion laptops, adds a 12-hour clock option and proper branded notifications, and fixes a GPU test crash, the auto-updater, and a clipped window.",
            new WhatsNewItem[]
            {
                // --- New features ---
                new("New: fan speed readings on Lenovo Legion and LOQ laptops",
                    "DeltaT can now read CPU and GPU fan RPM on Legion and LOQ machines. Fan speed is what lets DeltaT tell 'cooler because the fans are working harder' apart from 'genuinely cooling better', so without it the score falls back to raw temperature differences. Lenovo has moved this reading across three firmware interfaces over the years and left the old ones answering zero, which made a modern Legion look like it had no fans at all. DeltaT now tries all three and uses whichever actually responds. Verified on a Legion 7i Gen 9, and strictly read only, so your fan curves are never touched."),
                new("New: 12-hour clock option",
                    "Settings now has a toggle for 12-hour times with AM/PM instead of 24-hour. It applies everywhere a time appears: the history graphs and their hover readout, the remarks feed, and the dashboard. Takes effect straight away, no restart needed."),
                new("New: notifications now carry the DeltaT mark",
                    "Notifications now show the DeltaT logo as their main icon, which Windows 10 and 11 render as a proper toast card rather than a plain system balloon, so it is clear at a glance which app is talking. The tray icon also shows the logo during startup, before the first temperature reading arrives."),

                // --- Fixes ---
                new("Fixed: the GPU test could crash DeltaT on some newer graphics drivers",
                    "The GPU fingerprint now runs its load in a separate background process. On some early drivers for the newest NVIDIA cards (seen on an RTX 50-series laptop whose GPU also drives the display), that load could fault at the driver level, and a fault of that kind cannot be caught from inside the app, so it took DeltaT down mid-test. Isolated in its own process, it now kills only the helper and the test reports the failure instead."),
                new("Fixed: update failing with a 'cannot find the file specified' error",
                    "On some machines, especially DeltaT installed outside the default Program Files location, applying an update failed with 'The system cannot find the file specified'. DeltaT was launching its update helper by short name from its own install folder, which some Windows setups couldn't resolve. It now uses the helper's full system path from a location that always exists."),
                new("Fixed: buttons cut off at the bottom of this window",
                    "On some screen sizes and display scaling settings, the buttons along the bottom of this what's new window were clipped by the window edge and could not be clicked. It now sizes itself so they always fit."),

                // --- Notes ---
                new("Note: DeltaT now has a written privacy policy",
                    "There is now a full privacy policy on the project page. Nothing has changed, it just writes down what was always true: your readings, baselines and history stay in a database on your own machine. The only things that leave are the weather lookup, the version check, and a feedback report if you send one."),
            }),
        new WhatsNewRelease(new Version(2, 2, 0),
            "This release adds a fixed-temperature scoring mode and a tip jar, and fixes GPU detection, OmenMon coexistence, and a few unit and settings issues.",
            new WhatsNewItem[]
            {
                // --- New features ---
                new("New: score against a fixed indoor temperature",
                    "For a climate-controlled room, set your actual indoor temperature (Settings, Location & weather) and DeltaT scores your CPU/GPU rise over that instead of the outside weather. It keeps a separate baseline for this mode, so switching back and forth never mixes the two, and detection accuracy is unchanged."),
                new("New: Support DeltaT",
                    "You can now tip in crypto if DeltaT earned its keep. Totally optional. DeltaT stays free, no account, nothing collected."),
                new("New: tunable weather refresh",
                    "You can now set how often the outside temperature refreshes (1, 2, or 3 hours) instead of a fixed 3 hours. Handy near the equator where it swings hour to hour. Applies immediately."),
                new("New: warning notifications you can click",
                    "A warning toast now opens straight to the Remarks feed, where the full explanation and suggested fix live, instead of leaving you to find it."),
                new("New: this what's-new screen",
                    "DeltaT now shows a one-time summary like this after an update, so a new version never changes behaviour on you silently. Never on a fresh install, and only once per version."),

                // --- Fixes and refinements ---
                new("Fixed: wrong GPU on hybrid AMD laptops",
                    "On laptops with an AMD Ryzen chip (with built-in Radeon graphics) plus a separate gaming GPU, DeltaT could latch onto the sensorless integrated Radeon, so the dashboard or GPU fingerprint read the wrong chip or showed no sensor. It was worst when the gaming GPU had powered itself down to save battery (common on ASUS ROG and TUF laptops): with the real card asleep and invisible, DeltaT mistook the built-in Radeon for it, and because that Radeon shares a chip with the CPU, a GPU fingerprint could even record the CPU's temperature. DeltaT now asks Windows which cards physically exist, so it knows your gaming GPU is there even while it sleeps and never mixes the two up. An APU-only machine (no separate GPU) still keeps its readout."),
                new("Fixed: clearer message when the GPU fingerprint can't run",
                    "If your dedicated GPU is idle or switched off when you start a GPU fingerprint, DeltaT now tells you to wake it and try again, right away, instead of running the full load for a minute and a half and then failing with a confusing 'not enough sensor samples' error."),
                new("Fixed: OmenMon no longer clashes with DeltaT",
                    "On HP OMEN and Victus laptops, DeltaT reading fan RPM from the embedded controller could knock out OmenMon's readings (and the reverse). DeltaT now detects OmenMon and steps aside, reading fan speeds from its feed instead, so neither loses data."),
                new("Fixed: clearer indoor-mode reference",
                    "In fixed mode the Device view now reads 'indoor reference (fixed)' instead of calling it the outside reference, and no longer double-applies the weather-mode display offset."),
            }),
    };

    /// <summary>The highlights for a version, matched on Major.Minor.Build, or null when the
    /// release has no curated notes.</summary>
    public static WhatsNewRelease? For(Version v) =>
        Releases.FirstOrDefault(r =>
            r.Version.Major == v.Major && r.Version.Minor == v.Minor && r.Version.Build == v.Build);
}

/// <summary>Pure decision for whether to pop the what's-new window this launch. Separated from
/// the app shell so the once-per-upgrade rule (and the "never on a fresh install" rule) is
/// unit-tested rather than trusted. The caller always records the running version afterwards,
/// whatever this returns, so the popup can only ever fire once per version.</summary>
public static class WhatsNewGate
{
    /// <summary>Normalize to the three-part version the store records ("M.m.b"), dropping the
    /// build's revision field.</summary>
    public static string VersionKey(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    /// <summary>Returns the notes to show now, or null. Shows only on a genuine upgrade into a
    /// version that has curated notes: never on a first-ever run (onboarding covers that), never
    /// for a version already shown, never on a downgrade.</summary>
    public static WhatsNewRelease? Evaluate(Version running, string? lastShown, bool firstRun)
    {
        if (firstRun)
            return null; // fresh install: onboarding is the welcome, not a changelog
        var run = new Version(running.Major, running.Minor, Math.Max(0, running.Build));
        if (Version.TryParse(lastShown, out Version? shown) && shown >= run)
            return null; // already shown for this version (or newer), or a downgrade
        return WhatsNewNotes.For(run);
    }
}
