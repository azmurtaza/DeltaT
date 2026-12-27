# DeltaT Privacy Policy

*Effective 2026-12-27*

In short: almost nothing leaves your machine. This covers exactly what's
collected, when, and why, in the same plain terms as the app itself.

## By default: nothing

DeltaT is a local thermal diagnostician. It has no account, no login, and no
analytics SDK. Every sensor reading, learned baseline, score, and history
entry is written to a SQLite database at `%LOCALAPPDATA%\DeltaT` on your own
machine. Sharing is off by default.

Nothing you don't take action on is ever sent off your device.

## Optional thermal study

Existing users get a local preview on first open after upgrading to v2.6.6.
New installations get the invitation 30 days after first launch. Closing it
or choosing **No thanks** sends nothing and schedules another invitation
in 30 days. DeltaT shows a Windows notification when an invitation is due.
Use **Stop study reminders** to turn off invitations and their notifications.
You can reopen the preview from Settings >
Community > Thermal Study. Only **Agree and send now** authorizes the two reports below.
Skipping keeps all features. DeltaT sends the first report immediately from
the preceding 30 days of available measurements. The second uses the next
30 days and sends automatically when due or on next launch within seven days.
There is no recurring collection. An unsuccessful delivery may retry daily
for up to seven days. Missing readings can prevent participation.

Each report contains up to 240 plugged-in minute averages, selected across
lower and higher loads for CPU and discrete GPU. Fields are relative minute,
chip type, ambient source, temperature, ambient temperature, load, package
power, neighbouring package power and fan RPM. The two parts include a
schema version, part number and a shared random study ID. Neither report
includes names, serial numbers, location, calendar timestamps or files.

Azaan Murtaza receives these through Cloudflare Workers and private D1
storage to train and evaluate temperature models. Cloudflare processes
network information including IP addresses for delivery and rate limits
and may keep service logs. The report table stores receipt time. These
paired reports are pseudonymous. The study retains raw reports for up to
90 days. Cancel future sharing in the same settings before dispatch.
Cancellation cannot recall data already received or undo past training.

## Public support

Settings opens [GitHub Issues](https://github.com/azmurtaza/DeltaT/issues/new/choose).
DeltaT attaches no data. Issues are public. Never post study IDs, private
logs or security vulnerabilities there. See SECURITY.md for security reports.

## Services the app talks to directly

A few features need to reach a third party to work at all. These calls go
straight from your machine to that service; the developer never sees them:

**Weather & location** (not seen by developer)
Ambient-temperature correction resolves your position via Windows location
services, then queries Open-Meteo for weather and (optionally) BigDataCloud
for a place name to display. Used only to correct thermal readings for
outdoor temperature; you can pin a fixed indoor temperature instead in
Settings to skip this entirely.

**Update check** (not seen by developer)
On startup DeltaT asks GitHub's public releases API whether a newer version
exists. No machine or personal data is sent; it's the same request anyone's
browser makes visiting the releases page. Turn off in Settings → Updates if
you'd rather update manually.

## What DeltaT never does

- No usage analytics or automated crash reports. The study requires opt-in.
- No selling, sharing, or monetizing of any data.
- No tracking of tip-jar/donation activity; those pages just display static
  payment details.
- No cross-machine or cloud sync of your thermal history; it stays on the
  machine that recorded it.

## Contact

General privacy questions can be raised on GitHub without including personal information.
