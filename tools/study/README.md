# Thermal study operations

Keep collection disabled until the private storage and HTTPS route have passed a synthetic smoke test. The default build has no endpoint. No admin tokens are included in the app.

## Deployment

The deployed receiver is `https://deltat-study.amurtaza-bscs24seecs.workers.dev/v1/report`. From this directory with Wrangler 4 authenticated to the maintainer account, run the local receiver tests with Node 24. Create a database only when provisioning a new environment.

```powershell
node test.mjs
npx wrangler@4 d1 create deltat-study
```

Set database_id in wrangler.toml to the assigned D1 UUID. Keep the project private to its administrators. The public worker takes uploads only. Its rate limit uses a transient network address key. The report ID is random per enrollment and links the two windows. The schema accepts no text other than that ID and CPU or GPU. Treat submissions as unverified input.

```powershell
npx wrangler@4 d1 execute deltat-study --remote --file schema.sql
npx wrangler@4 deploy
```

Test a synthetic pair, duplicate and invalid input against the deployed /v1/report path. Expect 204 for valid input, 400 for invalid JSON data and 404 for GET. Confirm two records in D1 and check the hourly purge trigger. Build from the repository root with the verified endpoint set in the process environment as StudyEndpoint, which MSBuild imports. Run installer/build-installer.ps1. Clear the environment variable afterwards. Confirm the endpoint in the built assembly before publishing. Reuse that exact URL on subsequent versions so existing participants can cancel and complete the second report. Changing the endpoint requires fresh permission.

## Private processing

Use the authenticated D1 CLI. Never paste reports into GitHub or commit them. Save exports outside the checkout in a private directory, with one unique name per run. Run this example from `tools/study` in PowerShell 7 with the Python packages from `../training/requirements.txt` installed.

```powershell
$folder = Join-Path $env:LOCALAPPDATA ('DeltaT\study-' + (Get-Date -Format yyyyMMddHHmmss))
New-Item -ItemType Directory -Path $folder
npx wrangler@4 d1 execute deltat-study --remote --json --command "SELECT id,part,payload FROM reports ORDER BY id,part" > "$folder\raw.json"
python process.py "$folder\raw.json" "$folder\samples.csv"
python ../training/train_study.py "$folder\samples.csv" --out "$folder\evaluation"
```

Discard exports as soon as processing finishes and within 90 days of original receipt. The worker removes records from the live table hourly after 89 days. Monitor purge failures. A cancelled follow-up does not erase an already delivered report. For deletion, use a parameterized delete by study ID and purge matching local rows.

Rows represent selected AC minutes. The app selects up to 60 recent minutes below 40% load and 60 at or above 40% per chip, from each window. The processor only joins consecutive minutes within the same part, ambient mode and chip.

The trainer uses complete pairs and keeps both reports from each study ID in one partition across all models. It fits separate models by chip and ambient mode, excludes IDs from features and reports held-out temperature-rise error overall and at loads of 40% or higher. Each model needs four training pairs, two test pairs, 300 training minutes and 60 test minutes. Keep model artifacts private. The study cannot confirm repairs, hardware identity or fault causes. Never automatically feed incoming data into production scores.
