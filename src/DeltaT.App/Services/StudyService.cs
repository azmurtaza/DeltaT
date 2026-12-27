using System.Net.Http;
using System.Text;
using System.Text.Json;
using DeltaT.Core.Storage;

namespace DeltaT.App.Services;

internal sealed class StudyService : IDisposable
{
    // Set only to the maintainer's verified deployment before publishing.
    private static readonly string Endpoint = typeof(StudyService).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .Cast<System.Reflection.AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "StudyEndpoint")?.Value ?? "";
    public static bool Configured => Uri.TryCreate(Endpoint, UriKind.Absolute, out var u)
        && u.Scheme == "https" && u.AbsolutePath == "/v1/report";
    private const string Key = "study.consent.v1";
    private readonly DeltaTDb _db;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly HttpClient _http = new(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private volatile StudyState? _state;
    public StudyState? State => _state;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public StudyService(DeltaTDb db)
    {
        _db = db;
        if (!Configured || App.IsSimulated) return;
        try
        {
            using var c = db.Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT value FROM settings WHERE key=$key";
            q.Parameters.AddWithValue("$key", Key);
            if (q.ExecuteScalar() is string json)
                _state = JsonSerializer.Deserialize<StudyState>(json);
            if (_state is { Pending: true } s && s.Endpoint == Endpoint)
                _ = Task.Run(RunAsync);
        }
        catch { _state = null; }
    }

    private void Save(StudyState state)
    {
        using var c = _db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT OR REPLACE INTO settings(key,value) VALUES($key,$value)";
        q.Parameters.AddWithValue("$key", Key);
        q.Parameters.AddWithValue("$value", JsonSerializer.Serialize(state));
        q.ExecuteNonQuery();
        _state = state;
    }

    public StudyState Draft() => StudyState.Join(Guid.NewGuid(), Now, Endpoint);
    public string? Preview(StudyState draft) => StudyReport.Build(_db, draft);

    public async Task AgreeAsync(StudyState draft, string preview)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Configured || App.IsSimulated || State is not null || draft.Phase != "first") return;
            long now = Now;
            Save(draft with { Start = now, Next = now, SampleTime = draft.Start });
        }
        finally { _gate.Release(); }
        await AttemptAsync(preview).ConfigureAwait(false);
        _ = Task.Run(RunAsync);
    }

    public async Task CancelAsync()
    {
        _stop.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { if (State is { Pending: true } s) Save(s with { Phase = "cancelled" }); }
        finally { _gate.Release(); }
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested && State is { Pending: true } s && s.Endpoint == Endpoint)
            {
                if (s.Due(Now, Endpoint)) await AttemptAsync(null).ConfigureAwait(false);
                else await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(s.Next - Now, 1, 3600)), _stop.Token);
            }
        }
        catch { /* No upload if state cannot be persisted. Recheck on next launch. */ }
    }

    private async Task AttemptAsync(string? preview)
    {
        await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (!Configured || App.IsSimulated || State is not { } s || !s.Due(Now, Endpoint)) return;
            if (Now > s.Start + (s.Phase == "first" ? 7 : 37) * 86400L)
            {
                Save(s with { Phase = "expired" });
                return;
            }
            bool ok = false;
            try
            {
                string? body = preview ?? StudyReport.Build(_db, s);
                if (body == null) { Save(s with { Phase = "no data" }); return; }
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(Endpoint, content, _stop.Token).ConfigureAwait(false);
                ok = response.StatusCode == System.Net.HttpStatusCode.NoContent;
            }
            catch (Exception) when (!_stop.IsCancellationRequested) { }
            if (!_stop.IsCancellationRequested) Save(ok ? s.Delivered() : s.Retry(Now));
        }
        finally { _gate.Release(); }
    }

    public void Dispose() { _stop.Cancel(); _http.Dispose(); }
}
