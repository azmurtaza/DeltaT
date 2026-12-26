using Microsoft.Data.Sqlite;

namespace DeltaT.Core.Storage;

/// <summary>Owns the SQLite file (default: %LOCALAPPDATA%\DeltaT\deltat.db),
/// schema creation and migrations. Connections are cheap (pooled) — open one
/// per operation and dispose it.</summary>
public sealed class DeltaTDb
{
    public string DbPath { get; }
    private readonly string _connectionString;

    public DeltaTDb(string? dbPath = null)
    {
        DbPath = dbPath ?? DefaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        Migrate();
    }

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaT", "deltat.db");

    /// <summary>One-time carry-over of the store from the app's old name (Kelvin),
    /// so learned baselines and history survive the rename. No-op after the move.</summary>
    public static void MigrateLegacyStore()
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string oldDir = Path.Combine(root, "Kelvin");
            string newDir = Path.Combine(root, "DeltaT");
            if (!Directory.Exists(oldDir) || Directory.Exists(newDir))
                return;

            Directory.Move(oldDir, newDir);
            foreach ((string from, string to) in new[]
            {
                ("kelvin.db", "deltat.db"),
                ("kelvin.db-wal", "deltat.db-wal"),
                ("kelvin.db-shm", "deltat.db-shm"),
                ("kelvin-sim.db", "deltat-sim.db"),
                ("kelvin-sim.db-wal", "deltat-sim.db-wal"),
                ("kelvin-sim.db-shm", "deltat-sim.db-shm"),
                ("kelvin.log", "deltat.log"),
            })
            {
                string src = Path.Combine(newDir, from);
                if (File.Exists(src))
                    File.Move(src, Path.Combine(newDir, to), overwrite: false);
            }
        }
        catch
        {
            // A fresh store is the fallback; never block startup on the rename.
        }
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // NORMAL is the recommended synchronous level under WAL: batched sample
        // writes stop forcing a full fsync each commit, and WAL still guarantees
        // consistency (worst case on power loss: the last unsynced batch).
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    private void Migrate()
    {
        using var conn = Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteNonQuery();
        }

        long version;
        using (var get = conn.CreateCommand())
        {
            get.CommandText = "PRAGMA user_version;";
            version = (long)get.ExecuteScalar()!;
        }

        if (version < 1)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS samples(
                    ts        INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    temp      REAL,
                    hotspot   REAL,
                    load      REAL,
                    fan       REAL,
                    power     REAL,
                    throttling INTEGER NOT NULL DEFAULT 0,
                    ambient   REAL,
                    on_ac     INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS ix_samples_ts ON samples(ts);
                CREATE INDEX IF NOT EXISTS ix_samples_comp ON samples(kind, name, ts);

                -- One row per (minute, component, load bucket, ambient band, power source).
                -- band = -1 when ambient was unknown at the time.
                CREATE TABLE IF NOT EXISTS agg_minute(
                    minute    INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    bucket    INTEGER NOT NULL,
                    band      INTEGER NOT NULL,
                    on_ac     INTEGER NOT NULL,
                    n         INTEGER NOT NULL,
                    temp_sum  REAL    NOT NULL,
                    temp_min  REAL    NOT NULL,
                    temp_max  REAL    NOT NULL,
                    load_sum  REAL    NOT NULL,
                    delta_sum REAL    NOT NULL DEFAULT 0,
                    delta_n   INTEGER NOT NULL DEFAULT 0,
                    fan_sum   REAL    NOT NULL DEFAULT 0,
                    fan_n     INTEGER NOT NULL DEFAULT 0,
                    throttle_n INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(minute, kind, name, bucket, band, on_ac)
                );

                CREATE TABLE IF NOT EXISTS agg_hour(
                    hour      INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    bucket    INTEGER NOT NULL,
                    band      INTEGER NOT NULL,
                    on_ac     INTEGER NOT NULL,
                    n         INTEGER NOT NULL,
                    temp_sum  REAL    NOT NULL,
                    temp_min  REAL    NOT NULL,
                    temp_max  REAL    NOT NULL,
                    load_sum  REAL    NOT NULL,
                    delta_sum REAL    NOT NULL DEFAULT 0,
                    delta_n   INTEGER NOT NULL DEFAULT 0,
                    fan_sum   REAL    NOT NULL DEFAULT 0,
                    fan_n     INTEGER NOT NULL DEFAULT 0,
                    throttle_n INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(hour, kind, name, bucket, band, on_ac)
                );

                -- throttle | soak | remark | repaste | fingerprint | system
                CREATE TABLE IF NOT EXISTS events(
                    id       INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts       INTEGER NOT NULL,
                    type     TEXT    NOT NULL,
                    kind     TEXT,
                    name     TEXT,
                    severity INTEGER NOT NULL DEFAULT 0,
                    message  TEXT    NOT NULL,
                    data     TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_events_ts ON events(ts);
                CREATE INDEX IF NOT EXISTS ix_events_type ON events(type, ts);

                -- Learned healthy behaviour. epoch increments on every repaste,
                -- so history from before a repaste never pollutes the new baseline.
                CREATE TABLE IF NOT EXISTS baseline(
                    epoch     INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    band      INTEGER NOT NULL,
                    bucket    INTEGER NOT NULL,
                    delta_avg REAL    NOT NULL,
                    delta_p95 REAL,
                    soak_rate REAL,
                    fan_avg   REAL,
                    minutes   INTEGER NOT NULL,
                    updated   INTEGER NOT NULL,
                    PRIMARY KEY(epoch, kind, name, band, bucket)
                );

                CREATE TABLE IF NOT EXISTS settings(
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 2)
        {
            // The app used to be called Kelvin; stored remarks/events keep their
            // historical text, so rewrite the name once. Cosmetic but user-facing.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE events SET message = replace(replace(message, 'Kelvin', 'DeltaT'), 'kelvin', 'deltat');
                PRAGMA user_version = 2;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 3)
        {
            // Confidence-based calibration: each baseline cell now carries the standard
            // error of its mean delta, so calibration readiness and repaste verdicts can
            // be significance-tested. Additive and nullable — existing rows read as
            // "unknown SE" and are simply relearned on the next baseline rebuild.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE baseline ADD COLUMN delta_se REAL;
                PRAGMA user_version = 3;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 4)
        {
            // Each baseline cell now also stores its mean ABSOLUTE die temperature, not
            // just its rise-over-ambient. That absolute anchor is what lets scoring reason
            // across ambient bands physically (a colder outdoors can't make a healthy die
            // hotter) instead of naively borrowing another band's rise — the fix for
            // cold-weather false "Aging". Additive/nullable; legacy rows read as unknown
            // and are refilled on the next baseline rebuild.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE baseline ADD COLUMN temp_avg REAL;
                PRAGMA user_version = 4;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 5)
        {
            // Minute/hour aggregates now carry the hotspot-to-edge gap (GPU hotspot
            // minus edge temperature), and baseline cells learn this machine's own
            // healthy gap, so a WIDENING gap under load — the classic dried/pumped-out
            // paste signature — can feed the paste score, not just a remark. Different
            // GPU models run different natural gaps, so drift-vs-own-baseline is the
            // primary signal; fixed thresholds only backstop paste that was already
            // bad on install. Additive; legacy rows read as "no gap data".
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE agg_minute ADD COLUMN gap_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_minute ADD COLUMN gap_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN gap_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN gap_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE baseline ADD COLUMN gap_avg REAL;
                PRAGMA user_version = 5;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 6)
        {
            // Minute/hour aggregates and baseline cells now carry package POWER (watts).
            // Die-to-ambient thermal resistance is ΔT / P (°C per watt); comparing raw
            // ΔT silently assumes power was constant, so an undervolt reads as "paste
            // improved" and a heavier real workload at the same load% reads as "aging".
            // Storing power per cell lets scoring compare thermal RESISTANCE like-for-like
            // — the physically correct paste-health currency — and makes a deliberate
            // power-limit / undervolt / overclock change stop masquerading as paste drift.
            // Additive; legacy rows read as "no power data" and fall back to raw ΔT.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE agg_minute ADD COLUMN power_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_minute ADD COLUMN power_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN power_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN power_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE baseline ADD COLUMN power_avg REAL;
                PRAGMA user_version = 6;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 7)
        {
            // Per-cell power-state tagging. A single load bucket is often learned across two
            // power regimes — CPU boost/turbo ON and OFF, or two power-plan limits — because the
            // machine oscillates between them in normal use. Blended into the one baseline cell,
            // the mean power and rise sit BETWEEN the regimes, and because ΔT∝P is not perfectly
            // linear (leakage), the power-normalizer can't fully recover a reading taken at one
            // extreme: a healthy machine running boost-on then reads a small false "aging" bias
            // (measured ~1.5 score points) against a boost-off-blended cell. This table stores the
            // regime-separated SUB-cells (one row per power band within a bucket) beside the main
            // blended baseline, so scoring can match a reading to its own regime. It is purely
            // additive: only the scoring rise/power comparison consults it; the repaste verdict,
            // trend, adoption and calibration all keep reading the blended `baseline` table
            // unchanged, and a bucket that was only ever seen at one power regime gets no sub-cell
            // (the blended cell is the reference, exactly as before). pband = the power band index.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS baseline_power(
                    epoch     INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    band      INTEGER NOT NULL,
                    bucket    INTEGER NOT NULL,
                    pband     INTEGER NOT NULL,
                    delta_avg REAL    NOT NULL,
                    fan_avg   REAL,
                    temp_avg  REAL,
                    gap_avg   REAL,
                    power_avg REAL,
                    minutes   INTEGER NOT NULL,
                    updated   INTEGER NOT NULL,
                    PRIMARY KEY(epoch, kind, name, band, bucket, pband)
                );
                PRAGMA user_version = 7;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 8)
        {
            // Ambient-source mode. DeltaT can now score rise-over-ambient against either the
            // outside weather (mode 0, the original and default) or a user-set fixed indoor
            // temperature (mode 1). The two are physically incomparable — a fixed-21.5° rise and
            // a weather-outside rise measure the die against different references — so a reading's
            // mode must never blend with the other's, on ANY channel. Mode therefore becomes a
            // primary-key dimension of every learned aggregate and baseline, and a filter column on
            // the rate/throttle events, so both modes' baselines coexist and the active one is
            // chosen by the toggle. Purely additive and fail-safe: every existing row is mode 0
            // (the DEFAULT), and a weather-mode user's queries all pass mode 0, so nothing about
            // the shipped behaviour changes for anyone who never touches the fixed-temp toggle.
            //
            // The four learned tables carry mode in their PK, so recreate them (SQLite can't add a
            // PK column in place); events just gets a filter column.
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE agg_minute_v8(
                    minute    INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    bucket    INTEGER NOT NULL,
                    band      INTEGER NOT NULL,
                    on_ac     INTEGER NOT NULL,
                    n         INTEGER NOT NULL,
                    temp_sum  REAL    NOT NULL,
                    temp_min  REAL    NOT NULL,
                    temp_max  REAL    NOT NULL,
                    load_sum  REAL    NOT NULL,
                    delta_sum REAL    NOT NULL DEFAULT 0,
                    delta_n   INTEGER NOT NULL DEFAULT 0,
                    fan_sum   REAL    NOT NULL DEFAULT 0,
                    fan_n     INTEGER NOT NULL DEFAULT 0,
                    throttle_n INTEGER NOT NULL DEFAULT 0,
                    gap_sum   REAL    NOT NULL DEFAULT 0,
                    gap_n     INTEGER NOT NULL DEFAULT 0,
                    power_sum REAL    NOT NULL DEFAULT 0,
                    power_n   INTEGER NOT NULL DEFAULT 0,
                    mode      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(minute, kind, name, bucket, band, on_ac, mode)
                );
                INSERT INTO agg_minute_v8(minute,kind,name,bucket,band,on_ac,n,temp_sum,temp_min,temp_max,load_sum,delta_sum,delta_n,fan_sum,fan_n,throttle_n,gap_sum,gap_n,power_sum,power_n)
                    SELECT minute,kind,name,bucket,band,on_ac,n,temp_sum,temp_min,temp_max,load_sum,delta_sum,delta_n,fan_sum,fan_n,throttle_n,gap_sum,gap_n,power_sum,power_n FROM agg_minute;
                DROP TABLE agg_minute;
                ALTER TABLE agg_minute_v8 RENAME TO agg_minute;

                CREATE TABLE agg_hour_v8(
                    hour      INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    bucket    INTEGER NOT NULL,
                    band      INTEGER NOT NULL,
                    on_ac     INTEGER NOT NULL,
                    n         INTEGER NOT NULL,
                    temp_sum  REAL    NOT NULL,
                    temp_min  REAL    NOT NULL,
                    temp_max  REAL    NOT NULL,
                    load_sum  REAL    NOT NULL,
                    delta_sum REAL    NOT NULL DEFAULT 0,
                    delta_n   INTEGER NOT NULL DEFAULT 0,
                    fan_sum   REAL    NOT NULL DEFAULT 0,
                    fan_n     INTEGER NOT NULL DEFAULT 0,
                    throttle_n INTEGER NOT NULL DEFAULT 0,
                    gap_sum   REAL    NOT NULL DEFAULT 0,
                    gap_n     INTEGER NOT NULL DEFAULT 0,
                    power_sum REAL    NOT NULL DEFAULT 0,
                    power_n   INTEGER NOT NULL DEFAULT 0,
                    mode      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(hour, kind, name, bucket, band, on_ac, mode)
                );
                INSERT INTO agg_hour_v8(hour,kind,name,bucket,band,on_ac,n,temp_sum,temp_min,temp_max,load_sum,delta_sum,delta_n,fan_sum,fan_n,throttle_n,gap_sum,gap_n,power_sum,power_n)
                    SELECT hour,kind,name,bucket,band,on_ac,n,temp_sum,temp_min,temp_max,load_sum,delta_sum,delta_n,fan_sum,fan_n,throttle_n,gap_sum,gap_n,power_sum,power_n FROM agg_hour;
                DROP TABLE agg_hour;
                ALTER TABLE agg_hour_v8 RENAME TO agg_hour;

                CREATE TABLE baseline_v8(
                    epoch     INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    band      INTEGER NOT NULL,
                    bucket    INTEGER NOT NULL,
                    delta_avg REAL    NOT NULL,
                    delta_p95 REAL,
                    soak_rate REAL,
                    fan_avg   REAL,
                    minutes   INTEGER NOT NULL,
                    updated   INTEGER NOT NULL,
                    delta_se  REAL,
                    temp_avg  REAL,
                    gap_avg   REAL,
                    power_avg REAL,
                    mode      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(epoch, kind, name, band, bucket, mode)
                );
                INSERT INTO baseline_v8(epoch,kind,name,band,bucket,delta_avg,delta_p95,soak_rate,fan_avg,minutes,updated,delta_se,temp_avg,gap_avg,power_avg)
                    SELECT epoch,kind,name,band,bucket,delta_avg,delta_p95,soak_rate,fan_avg,minutes,updated,delta_se,temp_avg,gap_avg,power_avg FROM baseline;
                DROP TABLE baseline;
                ALTER TABLE baseline_v8 RENAME TO baseline;

                CREATE TABLE baseline_power_v8(
                    epoch     INTEGER NOT NULL,
                    kind      TEXT    NOT NULL,
                    name      TEXT    NOT NULL,
                    band      INTEGER NOT NULL,
                    bucket    INTEGER NOT NULL,
                    pband     INTEGER NOT NULL,
                    delta_avg REAL    NOT NULL,
                    fan_avg   REAL,
                    temp_avg  REAL,
                    gap_avg   REAL,
                    power_avg REAL,
                    minutes   INTEGER NOT NULL,
                    updated   INTEGER NOT NULL,
                    mode      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(epoch, kind, name, band, bucket, pband, mode)
                );
                INSERT INTO baseline_power_v8(epoch,kind,name,band,bucket,pband,delta_avg,fan_avg,temp_avg,gap_avg,power_avg,minutes,updated)
                    SELECT epoch,kind,name,band,bucket,pband,delta_avg,fan_avg,temp_avg,gap_avg,power_avg,minutes,updated FROM baseline_power;
                DROP TABLE baseline_power;
                ALTER TABLE baseline_power_v8 RENAME TO baseline_power;

                ALTER TABLE events ADD COLUMN mode INTEGER NOT NULL DEFAULT 0;

                PRAGMA user_version = 8;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 9)
        {
            // Cells now also carry the OTHER paste component's package power over the same
            // minutes (the discrete GPU's watts on a CPU cell, the CPU's on a GPU cell).
            //
            // A laptop shares one heatpipe stack between CPU and GPU, so the neighbour's heat
            // lands in this component's rise and has nothing to do with its paste. Measured on
            // the dev laptop over 18,948 minutes: holding CPU power at 13.5 W, the CPU's rise
            // still moves 22.1 to 30.6 °C as the GPU goes 5 to 35 W, and the same +9 °C appears
            // at 17 W and at 31 W of CPU power. Without this column the response fit blames
            // that heat on the CPU's own watts, which inflates its slope and then both invents
            // excess when watts fall and hides real degradation when they rise.
            //
            // Additive and fail-safe: legacy rows read null, the response is fitted on this
            // component's watts alone exactly as before, and a machine with one paste component
            // never populates it at all.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE agg_minute ADD COLUMN co_power_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_minute ADD COLUMN co_power_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN co_power_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN co_power_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE baseline ADD COLUMN co_power_avg REAL;
                ALTER TABLE baseline_power ADD COLUMN co_power_avg REAL;
                PRAGMA user_version = 9;
                """;
            cmd.ExecuteNonQuery();
        }

        if (version < 10)
        {
            // Historical clocks are unknown. A separate count keeps missing sensors
            // and pre-upgrade samples out of all clock averages.
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                ALTER TABLE samples ADD COLUMN clock_mhz REAL;
                ALTER TABLE agg_minute ADD COLUMN clock_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_minute ADD COLUMN clock_n INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN clock_sum REAL NOT NULL DEFAULT 0;
                ALTER TABLE agg_hour ADD COLUMN clock_n INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 10;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }
}
