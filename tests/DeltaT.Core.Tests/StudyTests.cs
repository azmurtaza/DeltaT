using System.Text.Json;
using DeltaT.Core.Storage;
using Xunit;

namespace DeltaT.Core.Tests;

public class StudyTests
{
    [Theory]
    [InlineData(true, 30)]
    [InlineData(false, 0)]
    public void InvitationsSurviveRestartsWithoutGrantingConsent(bool fresh, int days)
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var db = new DeltaTDb(file);
        try
        {
            var start = DateTimeOffset.UnixEpoch.AddDays(100);
            var due = start.AddDays(days);
            var invites = new StudyInvitations(new SettingsStore(db));
            invites.Initialize(start, fresh);
            invites = new StudyInvitations(new SettingsStore(db));
            invites.Initialize(start.AddDays(1), false);
            Assert.False(invites.Due(due.AddSeconds(-1), null, false));
            Assert.True(invites.Due(due, null, true));
            invites.ToastShown(due);
            Assert.False(invites.Due(due, null, true));
            Assert.True(invites.Due(due, null, false));
            invites.Dismiss(due, false);
            invites = new StudyInvitations(new SettingsStore(db));
            Assert.False(invites.Due(due.AddDays(30).AddSeconds(-1), null, false));
            Assert.True(invites.Due(due.AddDays(30), null, true));
            var joined = StudyState.Join(Guid.NewGuid(), 1000, "target");
            foreach (string phase in new[] { "first", "second", "complete", "cancelled", "expired" })
                Assert.False(invites.Due(due.AddDays(60), joined with { Phase = phase }, false));
            invites.Dismiss(due.AddDays(30), true);
            var saved = new SettingsStore(db);
            Assert.False(new StudyInvitations(saved).Due(due.AddDays(100), null, false));
            Assert.Null(saved.Get("study.consent.v1"));
        }
        finally
        {
            using var connection = db.Open();
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
            connection.Close();
            File.Delete(file);
        }
    }

    [Fact]
    public void TwoOnlyAndRespectWithdrawal()
    {
        var first = StudyState.Join(Guid.NewGuid(), 1000, "target");
        Assert.True(first.Due(1000, "target"));
        Assert.False(first.Due(1000, "other"));
        var second = first.Delivered();
        long due = 1000 + StudyState.Month;
        Assert.False(second.Due(due - 1, "target"));
        Assert.True(second.Due(due, "target"));
        Assert.False((second with { Phase = "cancelled" }).Due(due, "target"));
        Assert.False(second.Delivered().Due(due + StudyState.Month, "target"));
        Assert.False(second.Retry(due).Due(due + 10, "target"));
        Assert.True(second.Retry(due).Due(due + 86400, "target"));
    }

    [Fact]
    public void OnlyRelativeMinutesFromCorrectWindow()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var db = new DeltaTDb(file);
        try
        {
            var s = StudyState.Join(Guid.NewGuid(), 6000000, "target");
            Assert.Null(StudyReport.Build(db, s));
            using var c = db.Open();
            foreach (var (t, temp, ac) in new[] { (5999940,60,1),(6000000,65,1),(6000060,70,1),(6000120,80,0) })
            {
                using var q = c.CreateCommand();
                q.CommandText = """
                    INSERT INTO agg_minute(minute,kind,name,bucket,band,on_ac,n,temp_sum,temp_min,temp_max,
                        load_sum,delta_sum,delta_n,power_sum,power_n)
                    VALUES($t,'Cpu','private-name',2,1,$ac,1,$temp,$temp,$temp,50,$temp-20,1,25,1)
                    """;
                q.Parameters.AddWithValue("$t",t);
                q.Parameters.AddWithValue("$temp",temp);
                q.Parameters.AddWithValue("$ac",ac);
                q.ExecuteNonQuery();
            }
            foreach (var state in new[] { s, s.Delivered() })
            {
                string body = StudyReport.Build(db,state)!;
                Assert.DoesNotContain("private-name",body);
                Assert.DoesNotContain("60000",body);
                using var json = JsonDocument.Parse(body);
                var rows = json.RootElement.GetProperty("rows");
                Assert.Equal(1,rows.GetArrayLength());
                Assert.Equal(0,rows[0][0].GetInt32());
                Assert.Equal(state == s ? 60 : 70,rows[0][3].GetDouble());
                Assert.Equal(JsonValueKind.Null,rows[0][8].ValueKind);
            }
        }
        finally
        {
            using var connection = db.Open();
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
            connection.Close();
            File.Delete(file);
        }
    }
}
