# DeltaT

**Open-source CPU and GPU thermal diagnostics for Windows.**

DeltaT runs in the Windows system tray and learns how your CPU and GPU respond to load, weather, power draw and fan speed. When temperatures drift, it shows what changed and which cooling problems fit the readings.

[Project site](https://azmurtaza.github.io/DeltaT/) · [Download the latest Windows installer](https://github.com/azmurtaza/DeltaT/releases/latest) · [What changed in v2.6.0](https://github.com/azmurtaza/DeltaT/releases/tag/v2.6.0)

## Why is this laptop running hotter?

In this simulated month, the CPU draws about **35 W** in both periods. The fans spin faster, yet the CPU runs **13.9°C warmer** after correction. The gap persists even at idle. DeltaT flags restricted airflow and suggests checking for dust first.

![DeltaT 2.6 Readings view showing a 13.9°C rise above baseline, airflow warning, CPU score of 21 and GPU score of 33](docs/screenshots/dashboard.png)

**How did the CPU get 21?** Open **Why** to see the deductions for excess heat, throttling and faster heating. **Evidence** shows how much of the week DeltaT could compare. In this example, the CPU spent 41 hours under load and hit its thermal limit 11 times.

<details>
<summary>See the score breakdown and the underlying measurements</summary>

![CPU score breakdown with deductions and their share of the points lost](docs/screenshots/dashboard_why.png)

![Comparable time, loaded hours and thermal limit hits in the Evidence view](docs/screenshots/dashboard_evidence.png)

</details>

### When did it start?

Follow the daily CPU peaks across 30 days. The dashed line tracks outdoor temperature. The red **T** markers cluster in the final week as the CPU starts throttling.

![Thirty days of CPU temperatures, with a rising trend and eleven throttle events near the end](docs/screenshots/trends_cpu_30d.png)

### Did the workload change?

Compare the same load levels across two weeks. The orange line sits above the previous week from idle through full load. At full load the gap is **5.7°C** after correcting for weather.

![CPU temperature rise at five load levels for the last seven days versus the previous seven](docs/screenshots/trends_compare.png)

### What was the GPU doing at the time?

Hover over a point in **24H** to see a timestamped graphics clock sample and the average power for that minute. The clock at the top right stays live. Scroll to zoom or drag to pan.

![GPU temperature graph with a timestamped clock sample and minute-average power in the tooltip](docs/screenshots/trends_gpu_24h.png)

| GPU workload peaks over seven days | CPU and GPU fingerprint test |
| --- | --- |
| ![GPU temperature cycles and three thermal limit events](docs/screenshots/trends_gpu_7d.png) | ![Fingerprint results showing peak temperature, sustained temperature and heating rate](docs/screenshots/fingerprint_workup.png) |

## Why it is different

Most tools stop at "your temps are high". That is the easy half. The hard half is why, because a hot machine has many possible causes and only one of them is fixed by taking the cooler off.

DeltaT separates them by physics. Degraded paste raises the temperature only under load, makes the heat soak in faster, and makes it leave slower. Dust lifts every reading including idle, keeps the soak rate normal, and makes the fans work harder for the same result. A failing fan runs below the speed your own machine has always used at that load. A bad mount pulls the hottest point on the die away from the edge. An overclock moves the temperature because the wattage moved, not because the cooling changed. DeltaT watches all of those signals, weighs the evidence, and gives you a ranked diagnosis in plain English with the reasoning shown.

Raw temperatures are also misleading on their own. A 45 C summer afternoon can make healthy paste look dead, while an air conditioned room can hide paste that is quietly drying out. Every reading DeltaT judges is corrected for the outside temperature, for fan speed, and for the wattage your chip was actually pulling, so the seasons, your fan profile, and your undervolt cannot masquerade as paste degradation.

## Safe to leave installed, and safe to game with

Reading a CPU's temperature means reading the processor's own registers, and that needs a kernel driver. Most monitoring tools, DeltaT included until version 2.1.1, get there through an old driver called WinRing0. It works, and it is also a liability: while it is loaded, any program on your machine can use it to read and write kernel memory. Microsoft blocklists it, Windows Defender flags it as a hacking tool, and kernel anti-cheats refuse to run alongside it, which is why players of Battlefield 6, Valorant and other anti-cheat protected games find their game will not start while a monitoring tool is open. MSI Afterburner's driver has the same flaw, and ransomware has been caught abusing it to shut down antivirus.

DeltaT does not ship that driver any more. It reads the CPU through **PawnIO**, a modern signed driver that runs only verified code instead of handing out a general purpose key to the kernel. It is on no blocklist, anti-cheats accept it, and your games launch normally with DeltaT running. It is also faster than what it replaced. The installer offers to set it up for you, downloads it from the author's official release, and checks the signature before running anything, because a driver installer is exactly the kind of file you should never take on trust. If a previous version of DeltaT left WinRing0 on your machine, updating removes it.

You can also decline the driver entirely. DeltaT still runs, reads your fans, GPU, drive and battery, and on supported laptops still reads a real CPU temperature straight from the firmware, the same channel the manufacturer's own app uses. It tells you plainly which readings you are missing rather than showing you blanks.

Everything else DeltaT does is driver free by design, and nothing it measures ever leaves your machine. There is no account, no telemetry, and no cloud. The only thing that goes out is the weather, and the only thing that comes back is the outside temperature.

## What it does

- **Cause diagnosis, the headline feature**: a ranked verdict with confidence and evidence, not a single number. Paste, airflow and dust, fan fault, cooler mount, power configuration, hot room, no cooling headroom left, or simply healthy. The dashboard shows the likely cause next to the score, and the remarks feed names it as it happens
- **Per aspect health matrix**: every subsystem scored 0 to 100 against your own machine's baseline. PASTE, AIRFLOW, FANS, MOUNT, HEADROOM, plus a POWER column that reports how far your chip's wattage has moved from the baseline it learned. A healthy paste reads 100 while a choked airflow reads 0, instead of one paste flavoured verdict hiding everything else. Anything your hardware cannot measure reads as blank, never as a fake number
- **A measured accuracy claim, not a marketing one**: DeltaT ships a benchmark that injects known faults (degraded paste at several severities, dust, a failing fan, pump out, an overclock, an undervolt, a cold season, a hard frequency cap) through the same physics a real machine obeys, fans and hotspot gap riding the watts included, then runs the real scoring and diagnosis engine against them. Current results: it catches 99.9 percent of injected faults, clears 99.5 percent of the confounders without a false alarm, and attributes the cause correctly 99.7 percent of the time. The numbers are reproducible and guarded by tests, so a regression fails the build
- **Power normalized scoring**: a chip drawing fewer watts runs cooler for reasons that have nothing to do with its paste, so every comparison is corrected for wattage. It is not a simple ratio, because a temperature rise is not proportional to power: a large part of any rise is your room sitting above the outdoor temperature DeltaT scores against, plus board and voltage regulator heat, plus, on a laptop, the heat arriving from the neighbouring chip through the shared heatpipes. Scaling the rise by a watt ratio scales all of that too, which is a real bug that read a healthy machine as failing. DeltaT instead learns how your machine's rise actually answers power, from your own baseline, and moves the reference to the operating point each reading was taken at. An overclock that draws more power is not flagged as ageing paste, and an undervolt that lowers your temperatures cannot hide real degradation underneath. This covers the ordinary knobs too, not just the exotic ones. Turning Intel's CPU boost on or off changes how many watts your chip pulls, which changes its temperature, how fast it heats up and how fast it cools down, and none of that is your cooling. DeltaT corrects for all three, so a boost setting you changed months ago never reads as paste going bad. And if you routinely switch back and forth, so that one load level ends up learned partly with boost on and partly with boost off, DeltaT keeps the two apart instead of blending them into a misleading average, so a healthy machine that happens to be boosting cannot pick up a faint false hint of ageing. Even if you flip boost constantly, so that any given week is an unpredictable mix of both, the score stays put: the benchmark sweeps every possible mix and the verdict moves by about two points, close to the floor you would get from a machine that never changed at all
- **Frequency caps and deep power limits are respected, not misread**: lock your CPU to a low clock or set a hard power limit and everything downstream changes with it. The fans slow because there is less heat to move, the GPU hotspot gap narrows, the chip heats up and cools down at a fraction of its old pace. DeltaT knows all of that is the power knob, so none of it reads as a failing fan, a loose mount, or dying paste. And when a reading sits so far outside the power range your baseline was learned over that correcting it honestly is not possible, it says so and waits for a comparable load instead of guessing, because a corrected number that far from its reference would be a fabricated one. A genuinely failing fan on a capped machine is still caught, since it runs below even what the missing watts explain
- **It knows the difference between held back by heat and set to run cooler** (Intel): every other reading DeltaT takes is relative to your own machine's history, which means a brand new install has nothing to compare against yet. Intel chips publish two things that need no history at all: the power budget they are configured for (PL1 and PL2), and which limit is actually restraining them at this instant. So when a CPU is not reaching its full power, DeltaT can ask the chip itself why. If the processor reports that heat is the active limit while it draws below its own budget, cooling is the ceiling, and DeltaT says so from the very first fingerprint test with no baseline required. If instead the restraint is the power configuration, which is the case on any machine with boost switched off or a quiet power plan, that is by design and is never treated as a fault. The signal also sharpens the fan, airflow and mount diagnoses when heat genuinely is the cause. You can see your chip's budget on the Device page under Silicon limits. AMD publishes its limits through a different interface, so this one is Intel only for now and simply absent elsewhere rather than guessed at
- **Battery aware**: whether the charger is in is part of every comparison. Unplugged sessions run under battery power limits, so DeltaT has never let them into the temperature baseline, and the heat soak and cooldown measurements now respect the charger too, so a week of couch sessions on battery cannot read as your paste shedding heat slower. Thermal throttling is counted either way, because hitting the limit is real whatever the power source
- **A score that admits when it does not know**: the health number counts evidence against your baseline, so no evidence is not a perfect score. If DeltaT has a baseline but has not seen a comparable load run against it yet, it says it is waiting for load rather than reporting a confident 100 while every subsystem underneath honestly reads blank. A real fault is never hidden behind that, since throttling and peaks at the silicon limit are always scored
- **Cooldown tracking**: the same bad contact that slows heat into the die slows heat out of it, so DeltaT watches how fast your machine sheds heat when a game or a render finishes. It is the falling edge twin of the heat soak signal and it corroborates the paste verdict independently
- **Long term drift and step changes**: the score answers "hotter than normal right now". The trend answers "getting hotter week over week, and since when". DeltaT measures the slope in degrees per month and projects roughly how long until a repaste is worth doing, and separately detects a sudden step, the fingerprint of a discrete event like a knocked cooler or a fan that began to fail, and tells you which week to look at. Everything is season matched, so a warm July never reads as drift
- **Configurable warning limits**: overclockers can set their own concern temperature per component and switch off the near silicon limit warning for a rig that lives near its limit by design. Real throttle events are always counted and drift against your own baseline is always tracked, so turning down the noise never blinds the tool
- **Overall health score 0 to 100** for CPU and GPU: current temperature rise over ambient, per load bucket, against your machine's own learned baseline, never a spec sheet or a benchmark database
- **A fingerprint test for CPU and GPU that runs until the heat actually settles**: a short calm period, then full load held until the component stops climbing, while DeltaT watches how fast the heat soaks in and where it levels off. It is not a stopwatch, because the honest number is the steady state and every cooler reaches it at its own pace: a thin laptop is done in about a minute and a half, a desktop under a big air cooler is given the time it needs. The CPU test spins every core; the GPU test saturates the graphics card's compute engine directly, with no extra software to install, and it picks the real gaming GPU on hybrid laptops. Run it monthly and the weather corrected drift between runs is your cooling ageing. DeltaT nudges you when one is due, and you can keep using the rest of the app while a test runs. The test's own minutes are deliberately kept out of your learned history, because a stress test is a measuring tool and not something your machine normally does, so running one can never shift the normal it is being measured against
- **Hotspot gap tracking**: on GPUs that report a hotspot sensor, DeltaT learns your card's own normal hotspot to edge gap and treats a widening gap as the early warning it is, since pump out and dry out show up there long before the core reading moves
- **Fan speed awareness**: fan RPM is factored into every comparison, so switching between silent and performance modes does not get misread as paste health changing, and a fan running below the speed your machine has always used at that load is called out. On laptops the fans usually hide behind the embedded controller where standard tools cannot see them; on supported machines (Acer Nitro and Predator, Lenovo Legion and LOQ, ASUS ROG, TUF and Zenbook, HP's OMEN and Victus, and HP's business line of EliteBook, ProBook and Z) DeltaT reads CPU and GPU fan RPM straight from the vendor firmware, strictly read only, so it never touches your fan curves. On Legion and LOQ, Lenovo has moved that reading across three different firmware interfaces over the years and left the older ones still answering with zero, so DeltaT tries all three and uses whichever one actually reports a real speed. On OMEN and Victus that firmware channel is the embedded controller, reached safely through the same signed PawnIO driver DeltaT already uses for CPU temperatures, never a raw port poke, and DeltaT steps aside for OmenMon if you run it (reading fan speeds from its feed instead) so the two never knock each other's readings out. If your chassis is not supported, DeltaT loses fan normalization and nothing else
- **Light enough to leave running while you game**: reading a sensor is not free, and the two readings DeltaT needs most often, CPU and GPU, happen to be the two that the standard sensor library is slowest at. Asking it for a CPU temperature costs 125 milliseconds and the NVIDIA reading another 62, so DeltaT reads both itself instead, straight from the CPU's own thermal registers (0.7 milliseconds) and from the NVIDIA driver's own library (under a hundredth of a millisecond), and leaves the slow library only the handful of readings nothing else can provide, on a much slower clock. The whole monitoring loop costs about 1 percent of a single core, down from 7 to 10 percent, which is what removes the frame hitches people saw when a sensor read landed in the middle of a frame. Every fast path falls back to the old one automatically if your hardware does not support it, so it is faster where it can be and never wrong
- **Background capture control**: if sensor polling bothers you mid game, you can turn it off entirely in Settings, or slow the sampling interval down
- **SSD, battery, memory, and board**: thermal health and wear readouts (SMART wear level, battery wear) alongside the CPU and GPU scores, plus a memory card showing how much RAM is in use and, on machines whose modules expose a thermal sensor, how hot it is running. Memory has no thermal paste, so it is a readout and a history only and never enters a thermal verdict
- **Repaste verdict**: after you log a repaste and the new baseline settles, DeltaT compares before and after like for like (same load bucket, same ambient band, fan and power normalized) and calls it Improved, Unchanged, Worse, or Inconclusive. A worse result, meaning an air bubble, a bad mount, or pump out, raises a visible warning rather than a quiet note
- **History and trends**: full local history with 24h, 7d, 30d, and all time graphs (scroll to zoom, drag to pan), plus a monthly readout comparing this month with 30 days ago
- **Units and clock**: Celsius or Fahrenheit, and 24-hour or 12-hour times with AM/PM, set once in Settings and applied everywhere including the graphs and the remarks feed
- **Staleness detection**: if DeltaT has not run for 45 days or more with a locked baseline, it flags the score as unverified and offers a one click Recalibrate. Recalibration is verification, not amnesia: your history is never touched, and if the machine turns out to behave exactly as it used to, the old reference is adopted straight back
- **Provisional score while it learns**: instead of a blank dial for the first week, DeltaT shows an estimated score with a confidence readout the moment there is enough load to compare, and locks the real score by statistical confidence rather than a countdown
- **Automatic updates that prove what they downloaded**: DeltaT checks its own GitHub releases on startup and installs new versions quietly. Because that update runs with administrator rights, DeltaT checks the file against the SHA-256 digest GitHub publishes for it and refuses to run anything that does not match, byte for byte. Turn it off in Settings, or check on demand
- **Weather aware**: outside temperature via Open-Meteo, on a refresh cadence you can set (1, 2, or 3 hours, handy near the equator where it swings hour to hour). Location resolves from Windows positioning first (IP lookup only as a fallback) and names the nearest recognizable city rather than a small nearby village. No account needed
- **Fixed indoor temperature mode**: if your machine lives in a climate controlled room, you can score your temperature rise against a fixed indoor temperature you set instead of the outside weather. DeltaT keeps a separate baseline for this mode and switches between the two without ever mixing them, so neither regime pollutes the other, and detection accuracy is unchanged
- **Cooling setups, if your airflow changes day to day**: DeltaT cannot see airflow it has no sensor for, so a laptop cooler pad turned down, or a side panel taken off, just looks like the machine running hotter, which is exactly what degrading paste looks like. Name each arrangement you actually use in Settings and DeltaT learns a separate normal for each one, switching between them from Settings or the tray icon with nothing relearned and nothing thrown away. Recalibrate is still the right answer for a one-off permanent change like new fans or a clean out; this is for the changes you make and undo
- **A remarks feed that actually watches**: short observations as things happen, including temperatures climbing or falling at similar load, a silent fan profile trading degrees for quiet, a fan running slow for its own history, a widening hotspot gap, battery and SSD wear milestones, a throttle free month, drift and step changes, and fingerprint results. Rate limited, so it stays observant rather than noisy
- **Report a bug or idea**: a Feedback button in Settings sends your note straight to the developer, with no account and no public thread. Your app version, Windows version, and PC model ride along so a report is reproducible. Nothing else about your machine is sent. A warning notification is now clickable too, opening straight to the remark's full explanation, and after an update DeltaT shows a one-time summary of what changed so a new version never alters behaviour on you silently
- **Support DeltaT**: entirely optional, a tip jar in Settings if DeltaT earned its keep. DeltaT stays free with no account and nothing collected either way
- **Private by default**: every reading, baseline, score and history entry stays in a database on your own machine. The only things that ever leave are the weather lookup for your area, the check for a new version, and a feedback report if you choose to send one. Full details in [docs/PRIVACY.md](docs/PRIVACY.md)

## How the score works

DeltaT does not lock a final score on a fixed timer. It calibrates by confidence: it watches how precisely it knows your machine's normal temperature rise at each load level, session by session, and only locks once that reading is statistically solid. Stress the machine with games or heavy work and it locks sooner. Leave it idle and it keeps learning rather than guessing on data it has never seen. CPU and GPU lock independently, each at its own moment of confidence.

While it calibrates it still shows a provisional estimate the moment there is real load to compare, marked with how confident it is so far, so you are never staring at a blank dial, and it names the specific load and weather it is still short of rather than telling you to wait. If what it is short of is medium or heavy load, there is a calibration workout on the Fingerprint page that holds exactly those loads for a few minutes and is recorded as ordinary use. The fingerprint test itself will not help here: it is a measurement you compare month to month, deliberately kept out of the learned baseline. Absolute temperature limit warnings are active from the start regardless. Once the baseline locks, every new reading is compared against your machine's own history, bucketed by load and by outside temperature and corrected for fan speed and power draw, so seasons, fan profiles, and power settings do not create false alarms.

The diagnosis runs on the same evidence as the score, so the two can never disagree. The score tells you how far from normal you are. The diagnosis tells you which part of the cooling system is responsible, and the recommended action follows the cause: a dust driven 25 says clean it out, not repaste it.

## What it does not do

- **No cross machine comparison.** DeltaT never claims "60 C is normal for a 5800X". It tracks drift on your machine against your machine, which is the only honest reference there is
- **Fan normalization is RPM based.** It does not model AIO pump speed, radiator airflow, or case fan layout, so a cooling system change on a custom water loop can look like paste degradation. Hit Recalibrate after any hardware change to the cooling and DeltaT relearns from a clean reference, or set up cooling setups if it is a change you switch between
- **It cannot see inside your case.** Dust on a radiator, a blocked filter, an intake and exhaust imbalance, or an external cooler pad are inferred from their thermal signature, never observed directly. For an airflow change you make and undo regularly, declare it as a cooling setup (above) and each one keeps its own baseline; for a one-off permanent change, hit Recalibrate
- **Some laptop sensors are simply hidden.** Battery and board temperatures often sit behind the embedded controller. DeltaT shows them if Windows exposes them and leaves them blank if it does not, never faking a zero
- **MSI laptop fan RPM is not supported yet.** MSI exposes fan speed only through an embedded controller path that changes from model to model, so it is deliberately left out rather than shipped unverified. HP's OMEN and Victus keep fan speed behind the embedded controller too, but DeltaT now reads them through its signed driver (see above). Every other reading DeltaT takes is vendor neutral, so an unsupported chassis loses fan normalization and nothing else
- **Windows only**, by design

## Requirements

- Windows 10 or 11 (64-bit)
- Intel or AMD (Ryzen) CPU, including the newest parts. DeltaT reads the hottest core temperature either vendor exposes, and falls back to the CPU's own thermal registers on chips too new for the standard sensor library, which is what fixes the "my CPU temperature updates once every 20 seconds" problem on the latest Intel laptops
- Administrator rights. CPU temperature registers and storage SMART data require a kernel driver, the same as HWiNFO or HWMonitor. Non elevated runs will miss CPU package temps and drive health
- The **PawnIO** sensor driver, which the installer offers to set up for you and which many people already have from FanControl, OpenRGB or Libre Hardware Monitor. It is what lets DeltaT read the CPU's thermal registers, and unlike the old WinRing0 driver it is signed, blocklist clean, and accepted by kernel anti-cheats. See the safety section above. You can decline it and DeltaT still runs, minus CPU temperature, package power, throttle counting and headroom

## Install

Run **`DeltaT-Setup-<version>.exe`** and follow the wizard. It is a self contained build, so no separate .NET install is needed on the target machine. The setup:

- installs to `Program Files\DeltaT` and adds Start Menu and optional desktop shortcuts
- offers to install the PawnIO sensor driver, skipping it if you already have it. The download comes from the author's official release and its signature is verified before it is run. Uncheck that box and DeltaT installs anyway, without CPU register access. It also removes the old WinRing0 driver if an earlier DeltaT left one behind
- optionally registers a sign-in startup task so DeltaT launches straight into the system tray on every login. The task runs with elevated privileges so it can read CPU temps without a UAC prompt each time, and it is laptop-safe so it keeps running on battery. Uncheck that box during setup if you prefer to start it manually
- leaves your learned thermal history and settings in `%LOCALAPPDATA%\DeltaT` on uninstall, so reinstalling keeps the machine's baseline intact

Once installed, DeltaT keeps itself up to date. On startup it checks its GitHub releases and quietly installs any newer version, then restarts into the tray. You can turn that off in Settings and check on demand instead.

Launching the app while it is already running just brings up the existing window. Closing the window minimizes to tray. Quit from the tray menu.

## Build

```
dotnet build DeltaT.sln
dotnet test
dotnet run --project src/DeltaT.App     # run elevated for full sensor access
dotnet run --project src/DeltaT.Spike   # dumps every sensor to console for diagnostics
```

Requires the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`).

Run the detection benchmark, which is how the accuracy figures above are produced:

```
dotnet run --project src/DeltaT.Spike -- --eval
```

## Package the installer

```
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

Publishes a self-contained `win-x64` build and compiles `installer\DeltaT.iss` into `installer\out\DeltaT-Setup-<version>.exe`. Needs Inno Setup 6 (`winget install --id JRSoftware.InnoSetup`). The version is pulled from `<Version>` in `src/DeltaT.App/DeltaT.App.csproj`, so bump it there when cutting a new release.

## Contributing

Bug reports, especially from laptops I do not own, are the most useful thing you can send. Fan RPM support for Lenovo Legion is confirmed on real hardware; ASUS and HP support is written from public documentation but not yet confirmed. See [CONTRIBUTING.md](CONTRIBUTING.md).

Found a security problem? Please report it privately: [SECURITY.md](SECURITY.md).

## License

DeltaT is free software under the [GNU General Public License v3](LICENSE). You can read it, build it, and fork it. If you distribute a fork, it stays open under the same terms.

Two additional terms apply, permitted by section 7 of that license and set out in full in [NOTICE](NOTICE). A modified version must be renamed and must not present itself as DeltaT, and any promise you make to your own users is yours to keep rather than the original author's. They exist because a tool that runs with administrator rights and tells you your hardware is healthy is one a user has to be able to trace back to whoever actually built it.

**Only builds from [this repository's releases](https://github.com/azmurtaza/DeltaT/releases) are DeltaT.** The app updates itself from here and nowhere else, and it verifies that what it downloaded is byte for byte the file published here before it runs it. A copy obtained from anywhere else is somebody else's software, whatever it calls itself.

Third-party components and the services DeltaT talks to are listed in [NOTICE](NOTICE).

## Star History

<a href="https://www.star-history.com/?repos=azmurtaza%2Fdeltat&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=azmurtaza/deltat&type=date&theme=dark&legend=top-left" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=azmurtaza/deltat&type=date&legend=top-left" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=azmurtaza/deltat&type=date&legend=top-left" />
 </picture>
</a>
