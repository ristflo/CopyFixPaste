using System.Globalization;
using System.Text;

namespace CopyFixPaste.Services;

/// <summary>
/// Bounded operational diagnostics under %LOCALAPPDATA%\CopyFixPaste\logs.
/// Callers record only stage, duration and error category — never clipboard text, prompts,
/// model output, stderr or keys. A logging failure is swallowed and never affects the app.
/// </summary>
internal static class Diagnostics
{
    private const long MaxBytes = 256 * 1024;
    private const long Unknown = -1;

    private static readonly Lock Gate = new();
    private static string _logDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopyFixPaste", "logs");

    /// <summary>Size of the log file, counted here after one look at the disk so that a write needs no stat.</summary>
    private static long _length = Unknown;

    public static string LogDirectory
    {
        get => _logDirectory;
        set
        {
            lock (Gate)
            {
                _logDirectory = value;
                _length = Unknown;
            }
        }
    }

    public static string LogFile => Path.Combine(LogDirectory, "diagnostics.log");

    public static void Log(string stage, string message)
    {
        lock (Gate)
        {
            try
            {
                var file = LogFile;
                if (_length == Unknown)
                {
                    Directory.CreateDirectory(_logDirectory);
                    var info = new FileInfo(file);
                    _length = info.Exists ? info.Length : 0;
                }

                if (_length > MaxBytes)
                {
                    File.Move(file, Path.Combine(_logDirectory, "diagnostics.1.log"), overwrite: true);
                    _length = 0;
                }

                // Opened and closed per line, so no handle stays open while the app is idle.
                var line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{stage}] {message}{Environment.NewLine}";
                File.AppendAllText(file, line);
                _length += Encoding.UTF8.GetByteCount(line);
            }
            catch
            {
                // Diagnostics are best effort by design. Look at the disk again next time: the folder or
                // the file may have been removed.
                _length = Unknown;
            }
        }
    }

    /// <summary>
    /// Logs the type, HRESULT and stack trace of the exception and of every inner exception. A stack trace
    /// holds method names and line numbers, never user text. Messages are left out because they can
    /// contain URLs or content.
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
