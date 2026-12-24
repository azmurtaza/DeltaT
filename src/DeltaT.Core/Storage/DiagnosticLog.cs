using System.Text;

namespace DeltaT.Core.Storage;

/// <summary>Small, local error log. Independent of telemetry capture and SQLite.</summary>
public sealed class DiagnosticLog(string path)
{
    private const long FileLimit = 5 * 1024 * 1024;
    private const int MaxDetailChars = 16 * 1024;
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Detail, DateTimeOffset WrittenUtc)> _recent = new();
    private bool _enabled = true;

    public string Path { get; } = path;
    private string FirstArchive => Path + ".1";
    private string SecondArchive => Path + ".2";

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            _enabled = enabled;
            _recent.Clear();
        }
    }

    public long SizeBytes
    {
        get
        {
            lock (_gate)
                return Length(Path) + Length(FirstArchive) + Length(SecondArchive);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                File.Delete(Path);
                File.Delete(FirstArchive);
                File.Delete(SecondArchive);
            }
            catch (DirectoryNotFoundException) { }
            _recent.Clear();
        }
    }

    public void TrimLegacyLog()
    {
        lock (_gate)
            TrimLegacyLogLocked();
    }

    /// <summary>Returns whether this entry made it to disk. Logging failures must never crash the app.</summary>
    public bool TryWrite(string area, string detail, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_enabled)
                return false;

            if (detail.Length > MaxDetailChars)
                detail = detail[..MaxDetailChars] + " [truncated]";
            now = now.ToUniversalTime();
            if (_recent.TryGetValue(area, out var previous) && previous.Detail == detail &&
                now >= previous.WrittenUtc && now - previous.WrittenUtc < RepeatInterval)
                return false;

            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                long length = Length(Path);
                if (length > FileLimit)
                    return false; // Startup could not replace the legacy file. Never grow it.
                byte[] entry = Encoding.UTF8.GetBytes(FormattableString.Invariant(
                    $"[{now:yyyy-MM-dd HH:mm:ss}Z] {area}: {detail}\n"));
                if (length + entry.Length > FileLimit)
                {
                    if (File.Exists(FirstArchive))
                        File.Move(FirstArchive, SecondArchive, overwrite: true);
                    File.Move(Path, FirstArchive, overwrite: true);
                }
                using (var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    stream.Write(entry);
                _recent[area] = (detail, now);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private void TrimLegacyLogLocked()
    {
        if (Length(Path) <= FileLimit)
            return;

        // Copy only the newest portion, even if the old file is tens of gigabytes.
        // Replace in the same directory only after the tail has been written successfully.
        string temp = Path + ".trim";
        try
        {
            using (var source = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var destination = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.Seek(-FileLimit - 1, SeekOrigin.End);
                // Start on a line boundary, which also avoids splitting a UTF-8 character.
                for (int next = source.ReadByte(); next >= 0 && next != '\n'; next = source.ReadByte()) { }
                source.CopyTo(destination);
            }
            File.Move(temp, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static long Length(string file)
    {
        try { return new FileInfo(file).Length; }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
    }
}
