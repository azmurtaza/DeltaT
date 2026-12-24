using DeltaT.Core.Storage;
using Xunit;

namespace DeltaT.Core.Tests;

public sealed class DiagnosticLogTests : IDisposable
{
    private const int FileLimit = 5 * 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 20, 0, 0, TimeSpan.FromHours(5));
    private readonly string _directory = Directory.CreateTempSubdirectory("deltat-log-").FullName;
    private readonly DiagnosticLog _log;

    public DiagnosticLogTests() => _log = new DiagnosticLog(Path.Combine(_directory, "deltat.log"));

    [Fact]
    public void StartupKeepsRecentCompleteLinesFromAnOversizedLegacyLog()
    {
        using (var stream = File.Create(_log.Path))
            stream.SetLength(FileLimit + 2048);
        File.AppendAllText(_log.Path, "old partial line\nrecent error °C\n");

        _log.TrimLegacyLog();
        _log.TrimLegacyLog();

        Assert.Equal("recent error °C\n", File.ReadAllText(_log.Path));
        Assert.False(File.Exists(_log.Path + ".trim"));
    }

    [Fact]
    public void RotationCapsDiskUseAndClearPreservesHistoryDatabase()
    {
        string db = Path.Combine(_directory, "deltat.db");
        File.WriteAllText(db, "history");
        for (int i = 0; i < 4; i++)
        {
            using (var stream = File.OpenWrite(_log.Path))
                stream.SetLength(FileLimit);
            Assert.True(_log.TryWrite("startup", $"error {i}", Now));
        }

        Assert.Contains("error 3", File.ReadAllText(_log.Path));
        Assert.Equal(FileLimit, new FileInfo(_log.Path + ".1").Length);
        Assert.Equal(FileLimit, new FileInfo(_log.Path + ".2").Length);
        Assert.InRange(_log.SizeBytes, FileLimit * 2L, FileLimit * 3L);

        _log.Clear();

        Assert.Equal(0, _log.SizeBytes);
        Assert.Equal("history", File.ReadAllText(db));
    }

    [Fact]
    public void LoggingCanBeDisabledAndRepeatedErrorsAreThrottled()
    {
        _log.Configure(false);
        Assert.False(_log.TryWrite("sensors", "error", Now));
        Assert.Equal(0, _log.SizeBytes);

        _log.Configure(true);
        Assert.True(_log.TryWrite("sensors", "error", Now));
        Assert.False(_log.TryWrite("sensors", "error", Now.AddSeconds(5)));
        Assert.True(_log.TryWrite("sensors", "error", Now.AddSeconds(30)));
        Assert.Equal(2, File.ReadLines(_log.Path).Count());
        Assert.StartsWith("[2026-12-16 15:00:00Z]", File.ReadLines(_log.Path).First());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
