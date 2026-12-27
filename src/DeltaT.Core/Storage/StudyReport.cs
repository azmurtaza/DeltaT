using System.Text.Json;

namespace DeltaT.Core.Storage;

// Invitations and consent are independent. Only StudyService.AgreeAsync can schedule an upload.
public sealed class StudyInvitations(SettingsStore settings)
{
    public bool Disabled => settings.GetBool(SettingsKeys.StudyReminderOff, false);

    public void Initialize(DateTimeOffset now, bool freshInstall)
    {
        if (settings.GetTimestamp(SettingsKeys.StudyReviewDue) is null)
            settings.SetTimestamp(SettingsKeys.StudyReviewDue, freshInstall ? now.AddDays(30) : now);
    }

    public bool Due(DateTimeOffset now, StudyState? state, bool notification) =>
        state is null && !Disabled && settings.GetTimestamp(SettingsKeys.StudyReviewDue) <= now &&
        (!notification || settings.GetTimestamp(SettingsKeys.StudyToastDue) is not { } next || next <= now);

    public void ToastShown(DateTimeOffset now) =>
        settings.SetTimestamp(SettingsKeys.StudyToastDue, now.AddDays(30));

    public void Dismiss(DateTimeOffset now, bool disabled)
    {
        settings.SetBool(SettingsKeys.StudyReminderOff, disabled);
        settings.SetTimestamp(SettingsKeys.StudyReviewDue, now.AddDays(30));
    }
}

public sealed record StudyState(Guid Id, long Start, string Endpoint, string Phase, long Next, int Attempts, long SampleTime = 0)
{
    public const long Month = 30L * 86400;
    public static StudyState Join(Guid id, long now, string endpoint) =>
        new(id, now, endpoint, "first", now, 0);

    public bool Pending => Phase is "first" or "second";
    public bool Due(long now, string endpoint) =>
        Id != Guid.Empty && Start > 0 && Endpoint == endpoint && Pending &&
        now >= Next && now >= Start + (Phase == "second" ? Month : 0);

    public StudyState Delivered() => Phase == "first"
        ? this with { Phase = "second", Next = Start + Month, Attempts = 0 }
        : this with { Phase = "complete" };

    public StudyState Retry(long now) => Attempts >= 6
        ? this with { Phase = "expired" }
        : this with { Attempts = Attempts + 1, Next = now + 86400 };
}

public static class StudyReport
{
    // Only include bounded numeric fields. Device names never leave SQLite.
    public static string? Build(DeltaTDb db, StudyState state)
    {
        using var connection = db.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            WITH minutes AS (
              SELECT minute, kind, mode,
                round(sum(temp_sum)/sum(n),1) temp,
                round((sum(temp_sum)-sum(delta_sum))/sum(n),1) ambient,
                round(sum(load_sum)/sum(n),1) load,
                round(sum(power_sum)/sum(power_n),1) watts,
                round(sum(co_power_sum)/sum(co_power_n),1) other,
                round(sum(fan_sum)/sum(fan_n)) rpm
              FROM agg_minute
              WHERE on_ac=1 AND kind IN ('Cpu','GpuDiscrete')
                AND minute >= $from AND minute < $end
              GROUP BY minute,kind,mode
              HAVING count(distinct name)=1 AND sum(n)>0 AND sum(delta_n)=sum(n) AND sum(power_n)>0
            ), ranked AS (
              SELECT *, row_number() OVER (PARTITION BY kind,load>=40 ORDER BY minute DESC,mode) rn
              FROM minutes
            )
            SELECT minute,kind,mode,temp,ambient,load,watts,other,rpm
            FROM ranked WHERE rn<=60 ORDER BY minute,kind,mode
            """;
        // Exclude the minute containing consent so the two windows never overlap.
        long cutoff = (state.Phase == "first" && state.SampleTime > 0 ? state.SampleTime : state.Start) / 60 * 60;
        long end = state.Phase == "first" ? cutoff : cutoff + StudyState.Month;
        cmd.Parameters.AddWithValue("$from", end - StudyState.Month + 60);
        cmd.Parameters.AddWithValue("$end", end);
        using var r = cmd.ExecuteReader();
        List<object?[]> rows = new();
        long? start = null;
        while (r.Read())
        {
            start ??= r.GetInt64(0);
            object? Value(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
            rows.Add(new object?[] { (r.GetInt64(0)-start.Value)/60,
                r.GetString(1) == "Cpu" ? "CPU" : "GPU", r.GetInt32(2),
                Value(3), Value(4), Value(5), Value(6), Value(7), Value(8) });
        }
        if (rows.Count == 0) return null;
        return JsonSerializer.Serialize(new { schema = 1, id = state.Id.ToString("N"),
            part = state.Phase == "first" ? 1 : 2, rows });
    }
}
