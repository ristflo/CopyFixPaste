using System.Globalization;
using System.Text;

namespace CopyFixPaste.Services;

/// <summary>
/// Bounded operational diagnostics in the "logs" folder next to the config. Callers record only stage, duration
/// and error category — never clipboard text, prompts, model output, stderr or keys. A logging failure is
/// swallowed and never affects the app.
/// </summary>
/// <remarks>
/// The log folder is known only once the config is located, so lines logged before <see cref="Initialize"/> are
/// kept in memory (a bounded number) and written when it is called.
/// </remarks>
internal static class Diagnostics
{
    private const long MaxBytes = 256 * 1024;
    private const long Unknown = -1;
    private const int MaxPendingLines = 200;

    private static readonly Lock Gate = new();
    private static readonly Queue<string> Pending = new();
    private static string? _logDirectory;

    /// <summary>Size of the log file, counted here after one look at the disk so that a write needs no stat.</summary>
    private static long _length = Unknown;

    /// <summary>The log folder, or null before <see cref="Initialize"/>.</summary>
    public static string? LogDirectory
    {
        get
        {
            lock (Gate) return _logDirectory;
        }
    }

    public static string? LogFile => LogDirectory is { } folder ? Path.Combine(folder, Installation.AppFiles.LogFile) : null;

    /// <summary>Starts writing to <paramref name="logFolder"/>, beginning with the lines logged so far.</summary>
    public static void Initialize(string logFolder)
    {
        lock (Gate)
        {
            _logDirectory = logFolder;
            _length = Unknown;
            while (Pending.TryDequeue(out var line)) Append(line);
        }
    }

    public static void Log(string stage, string message)
    {
        var line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{stage}] {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (_logDirectory is null)
            {
                if (Pending.Count == MaxPendingLines) Pending.Dequeue();
                Pending.Enqueue(line);
                return;
            }
            Append(line);
        }
    }

    /// <summary>Writes one line. Called under <see cref="Gate"/> with a known folder.</summary>
    private static void Append(string line)
    {
        try
        {
            var folder = _logDirectory!;
            var file = Path.Combine(folder, Installation.AppFiles.LogFile);
            if (_length == Unknown)
            {
                Directory.CreateDirectory(folder);
                var info = new FileInfo(file);
                _length = info.Exists ? info.Length : 0;
            }

            if (_length > MaxBytes)
            {
                File.Move(file, Path.Combine(folder, Installation.AppFiles.RotatedLogFile), overwrite: true);
                _length = 0;
            }

            // Opened and closed per line, so no handle stays open while the app is idle.
            File.AppendAllText(file, line);
            _length += Encoding.UTF8.GetByteCount(line);
        }
        catch
        {
            // Diagnostics are best effort by design. Look at the disk again next time: the folder or the file
            // may have been removed.
            _length = Unknown;
        }
    }

    /// <summary>
    /// Logs the type, HRESULT and stack trace of the exception and of every inner exception. A stack trace holds
    /// method names and line numbers, never user text. Messages are left out because they can contain URLs or
    /// content.
    /// </summary>
    public static void Error(string stage, Exception ex)
    {
        var text = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            text.Append(ReferenceEquals(e, ex) ? "error " : "caused by ")
                .Append(e.GetType().FullName).Append(CultureInfo.InvariantCulture, $" (0x{e.HResult:X8})")
                .AppendLine().AppendLine(e.StackTrace);
        }
        Log(stage, text.ToString().TrimEnd());
    }
}
