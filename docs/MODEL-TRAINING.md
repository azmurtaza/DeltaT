# DeltaT model training

The offline experiment predicts the mean CPU or discrete GPU temperature rise above ambient for a completed minute. A positive residual means the component ran hotter than predicted. The models learn observed behaviour, which can include pre-existing cooling problems. They cannot identify the cause of extra heat on their own.

## Reproduce the experiment

Run from the checkout root in PowerShell with 64-bit Python. The trainer uses the native LightGBM Python package. The Windows app has no new dependency. Installing packages requires access to a package index. Training runs locally.

```powershell
$homeML = Join-Path $env:LOCALAPPDATA 'DeltaT\training'
python -m venv "$homeML\venv"
$python = "$homeML\venv\Scripts\python.exe"
& $python -m pip install -r tools/training/requirements.txt
& $python -B -m unittest discover -s tools/training -v
$out = Join-Path $homeML (Get-Date -Format 'yyyyMMdd-HHmmss')
& $python -B tools/training/train.py --out $out
```

The default source is %LOCALAPPDATA%\DeltaT\deltat.db. Pass --db with a path to select a different SQLite database. Use --mode 1 for fixed indoor ambient instead of the default outdoor mode. Keep simulated runs separate. A read-only transaction captures one consistent view of the database. Repeating a run against a live database can include new minutes or lose older ones to retention.

Each run requires a new directory outside the repository. Keep the model files and metrics private. The metrics include device names and dates. The script saves one LightGBM text file per eligible device and a metrics.json manifest with ordered inputs, parameters, split boundaries, counts and errors. It reloads each file and checks predictions against the in-memory fit. Ridge is a comparison only. Nothing is installed into the app or automatically retrained.

## Data and evaluation

1. Select AC minutes from agg_minute starting at the component's current epoch. Separate devices by kind and name. Sum bucket totals before dividing by sample counts. Require complete ambient coverage and at least one valid power reading. Do not mix ambient sources.
2. Use the minute's own watts, neighbouring chip watts, load percentage, ambient temperature, RPM and the preceding minute's two wattages. Reset history across gaps. Unavailable readings remain missing for LightGBM. Ambient is recovered from paired temperature and rise sums. Neither measured die temperature nor prior rise is a model input.
3. Predict rise in degrees Celsius. Add ambient back for expected die temperature. Use actual minus predicted for the residual. This estimates normal behaviour at the observed operating point, not a future temperature.
4. Reserve the last roughly 20% of observed UTC days for testing. Remove the hour before the boundary from training. Require five observed days, 300 training minutes and 60 test minutes at minimum. These are experiment guardrails only. A long session can span midnight.
5. Fit 100 small boosted trees with fixed parameters and one CPU thread. Compare with Ridge using the same features, training-only mean imputation, standardization and an L2 penalty of 1. Report MAE, RMSE and signed bias over all test minutes and separately for minute-average load of at least 40%. Lower MAE is better. A positive bias indicates underprediction.

## First real-machine run on 27 December 2026

The test period covered 22â€“27 December UTC. The CPU used 3,388 training minutes and the discrete GPU used 3,311. Each had 2,152 held-out minutes. The retained history started after calibration locked, so this is a retrospective prediction test. The historical window cannot recreate the original calibration. The run used Python 3.8.10, LightGBM 4.6.0, NumPy 1.24.4 and SciPy 1.10.1.

| Test subset | Minutes | Ridge MAE Â°C | LightGBM MAE Â°C |
| --- | ---: | ---: | ---: |
| CPU overall | 2,152 | 1.26 | 1.77 |
| CPU loaded | 117 | 1.49 | 1.15 |
| GPU overall | 2,152 | 2.17 | 1.73 |
| GPU loaded | 227 | 2.41 | 1.05 |

LightGBM performed best under load on both chips. Ridge was better overall on the CPU. These are correlated minutes from one machine. The comparison does not measure diagnostic accuracy or improvement over the production ThermalResponse and ScoringEngine pipeline.

## Before live use

- Repeat on untouched later sessions and more machines. Compare against the production baseline on matched windows. Record coverage, workload mix and error by session. Investigate the CPU regression at low loads.
- Test without RPM because fans react to temperature and could conceal genuine deterioration. Check missing sensors, changing room temperatures, power limits and cooling profile changes. The experiment does not split cooling profiles within an epoch.
- Use verified maintenance outcomes and the synthetic fault suite to check false alarms and missed faults. Target at least 20% lower loaded MAE versus the production reference without sacrificing fault detection.
- For a future shadow run, train only on accepted calibration data, freeze by device, epoch, ambient source and cooling profile, and invalidate on recalibration. Verify C# inference parity and tray CPU and memory costs before enabling it. Preserve all existing warnings and fallback paths.

## Version 2.6.5 study

See [the receiver guide](../tools/study/README.md) for deployment, consent,
processing and exclusions. Use whole study IDs for dataset splits. The two
windows track change and do not establish any maintenance or fault label.

## Independent GPU service cases

P. Karydopoulos, G. Tyrannidis and I. Kudlaienko (2026), [Thermal Interface Performance Benchmark Dataset for Consumer GPUs](https://doi.org/10.5281/zenodo.18823747), © Computer Systems, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Both original Zenodo archives matched the published MD5 digests. The table below is a derived summary of CSV rows with GPU Core Load at least 90%.

| Hardware | Before / after samples | Mean core °C | Mean hotspot °C | Mean power W |
| --- | --- | --- | --- | --- |
| Gigabyte RTX 2080 | 87 / 87 | 79.5 → 62.9 | 106.9 → 74.8 | 195.5 → 237.4 |
| Legion Slim 5 RTX 4070 Laptop | 86 / 87 | 69.5 → 61.2 | 76.7 → 67.5 | 97.9 → 95.0 |

Separate service cases, held out from training. Power changed markedly on the 2080. The observations cannot isolate paste from other service changes or establish detection accuracy.
