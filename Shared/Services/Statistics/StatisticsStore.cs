using System.Text;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Statistics;

/// <summary>
/// The local statistics in <c>CopyFixPaste.stats.json</c> next to the config. Timing samples are always kept, for the
/// completion estimate: the last <see cref="SamplesPerSetup"/> per provider, model and thinking level, at most
/// <see cref="MaxSamples"/> in all. The daily totals are kept only while statistics are on. Nothing here holds text.
/// </summary>
/// <remarks>
/// Nothing touches the disk on the calling thread. The file is read once, in the background, on first use; records
/// that arrive before it is read are added afterwards. Writes are debounced (at most one per
/// <see cref="DefaultWriteDelay"/>), run on the thread pool and are atomic (temp file + replace); <see cref="Flush"/>
/// writes what is left on exit. A damaged file is renamed aside and a new one started. A file that exists but can't
/// be read is never overwritten: the statistics then stay in memory for this session.
/// </remarks>
internal sealed class StatisticsStore : IRewriteStatistics
{
    public const string FileName = "CopyFixPaste.stats.json";
    public const int SamplesPerSetup = 200;
    public const int MaxSamples = 2000;
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Options = new() { Converters = { new LenientEnumConverterFactory() } };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TimeProvider _time;
    private readonly TimeSpan _writeDelay;
    private readonly Lock _gate = new();
    private readonly Lock _fileGate = new();
    private readonly List<(TimingSample Sample, DateOnly Day, DayStats? Totals)> _early = [];
    private StatisticsFile _data = new();
    private Task? _loading;
    private bool _loaded, _dirty, _writeScheduled, _readOnly;

    /// <param name="writeDelay">How long a write waits for more records. Tests pass zero.</param>
    public StatisticsStore(string filePath, TimeProvider? time = null, TimeSpan? writeDelay = null)
    {
        FilePath = filePath;
        _time = time ?? TimeProvider.System;
        _writeDelay = writeDelay ?? DefaultWriteDelay;
    }

    public string FilePath { get; }

    /// <summary>The write the last record scheduled; tests wait for it.</summary>
    internal Task PendingWrite { get; private set; } = Task.CompletedTask;

    /// <summary>Starts reading the file in the background, once. Awaiting it waits until the data is there.</summary>
    public Task LoadAsync()
    {
        lock (_gate)
        {
            return _loading ??= Task.Run(Load);
        }
    }

    public TimeSpan Estimate(RewriteSetup setup, int textLength)
    {
        _ = LoadAsync();
        lock (_gate)
        {
            // Until the file is read, the samples of this session are all there is.
            return CompletionEstimator.Estimate(_loaded ? _data.Samples : _early.Select(e => e.Sample), setup, textLength);
        }
    }

    public void Record(RewriteRecord record, bool fullStatistics)
    {
        var now = _time.GetLocalNow();
        var result = record.Result;
        var sample = new TimingSample(now, record.Setup.Provider, record.Setup.Model, record.Setup.Thinking, record.Text.Length,
            result.Text?.Length ?? 0, (long)record.Duration.TotalMilliseconds, result.IsSuccess);
        var totals = fullStatistics ? Count(record) : null;
        var day = DateOnly.FromDateTime(now.DateTime);

        _ = LoadAsync();
        lock (_gate)
        {
            if (!_loaded)
            {
                _early.Add((sample, day, totals));
                return;
            }
            Apply(sample, day, totals);
        }
        ScheduleWrite();
    }

    /// <summary>What one call adds to its day: counts for a success, only the failure otherwise.</summary>
    internal static DayStats Count(RewriteRecord record)
    {
        var result = record.Result;
        if (!result.IsSuccess) return new DayStats { Failures = 1 };

        var output = result.Text!;
        var stats = new DayStats
        {
            Rewrites = 1,
            InputWords = TextCounts.Words(record.Text),
            OutputWords = TextCounts.Words(output),
            TotalDurationMs = (long)record.Duration.TotalMilliseconds,
        };
        if (result.Usage is { } usage)
        {
            stats.InputTokens = usage.InputTokens;
            stats.OutputTokens = usage.OutputTokens;
        }
        else
        {
            // What the model read: the system prompt with its framing and the wrapped text.
            var format = PromptFormat.For(record.Prompt, record.Text);
            int input = format.SystemPrompt.Length + format.UserMessage.Length;
            stats.InputTokens = TextCounts.EstimateTokens(input);
            stats.OutputTokens = TextCounts.EstimateTokens(output.Length);
            stats.TokensEstimated = 1;
        }
        return stats;
    }

    /// <summary>A copy of the daily totals, by date. Load first, or it may be empty.</summary>
    public Dictionary<DateOnly, DayStats> Totals()
    {
        lock (_gate)
        {
            var days = new Dictionary<DateOnly, DayStats>();
            foreach (var (key, stats) in _data.Days)
            {
                if (StatisticsFile.TryParseDay(key, out var date)) days[date] = stats.Copy();
            }
            return days;
        }
    }

    /// <summary>A copy of the timing samples, oldest first.</summary>
    public List<TimingSample> Samples()
    {
        lock (_gate) return [.. _data.Samples];
    }

    /// <summary>
    /// Clears the daily totals and writes the file. The timing samples stay: the progress estimate needs them. False when
    /// the file could not be written: the totals are then cleared in memory only and are back after a restart, unless a
    /// later write works.
    /// </summary>
    public async Task<bool> ResetTotalsAsync()
    {
        await LoadAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _data.Days.Clear();
            _dirty = true;
        }
        return await Task.Run(WriteIfDirty).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes unsaved records now, on the calling thread. For exit. Waits up to 2 seconds for a load still running, so
    /// the records made before the file was read are not lost.
    /// </summary>
    public void Flush()
    {
        try
        {
            Task? loading;
            lock (_gate) loading = _loading;
            try { loading?.Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { } // Load catches what it expects; anything else was logged as unobserved
            WriteIfDirty();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("statistics", ex);
        }
    }

    // ---------------- In memory, under _gate ----------------

    private void Apply(TimingSample sample, DateOnly day, DayStats? totals)
    {
        AddSample(_data.Samples, sample);
        if (totals is not null)
        {
            var key = StatisticsFile.DayKey(day);
            if (!_data.Days.TryGetValue(key, out var stats)) _data.Days[key] = stats = new DayStats();
            stats.Add(totals);
        }
        _dirty = true;
    }

    /// <summary>Appends a sample and drops the oldest of its setup beyond 200, then the oldest overall beyond 2,000.</summary>
    internal static void AddSample(List<TimingSample> samples, TimingSample sample)
    {
        samples.Add(sample);
        bool SameSetup(TimingSample s) => s.Provider == sample.Provider && s.Model == sample.Model && s.Thinking == sample.Thinking;
        if (samples.Count(SameSetup) > SamplesPerSetup) samples.RemoveAt(samples.FindIndex(SameSetup));
        if (samples.Count > MaxSamples) samples.RemoveRange(0, samples.Count - MaxSamples);
    }

    // ---------------- File ----------------

    /// <summary>For tests: runs at the start of the load, to hold it up.</summary>
    internal Action? LoadStartingForTest { get; init; }

    private void Load()
    {
        LoadStartingForTest?.Invoke();
        var data = new StatisticsFile();
        bool readOnly = false;
        try
        {
            if (File.Exists(FilePath)) data = Parse(File.ReadAllText(FilePath, Utf8));
        }
        catch (JsonException)
        {
            SetAside();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("statistics", $"not read ({ex.GetType().Name}); kept in memory this session");
            readOnly = true;
        }

        bool any;
        lock (_gate)
        {
            _data = data;
            _readOnly = readOnly;
            _loaded = true;
            foreach (var (sample, day, totals) in _early) Apply(sample, day, totals);
            any = _early.Count > 0;
            _early.Clear();
        }
        if (any) ScheduleWrite();
    }

    private static StatisticsFile Parse(string json)
    {
        var data = JsonSerializer.Deserialize<StatisticsFile>(json, Options) ?? throw new JsonException("empty");
        data.Samples = data.Samples?.Where(s => s is not null).OrderBy(s => s.At).ToList() ?? [];
        data.Days = new SortedDictionary<string, DayStats>(
            (data.Days ?? []).Where(d => d.Value is not null).ToDictionary(d => d.Key, d => d.Value), StringComparer.Ordinal);
        return data;
    }

    /// <summary>Renames a damaged file aside, so a new one can start and the old one can still be looked at.</summary>
    private void SetAside()
    {
        try
        {
            var name = $"CopyFixPaste.stats.damaged-{File.GetLastWriteTime(FilePath):yyyyMMdd-HHmmss}.json";
            File.Move(FilePath, Path.Combine(Path.GetDirectoryName(FilePath)!, name), overwrite: true);
            Diagnostics.Log("statistics", $"damaged file renamed to {name}; starting a new one");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("statistics", $"damaged file not renamed ({ex.GetType().Name}); starting a new one");
        }
    }

    /// <summary>One write per delay, however many records arrive in it. Only a scheduled write exists, never an idle timer.</summary>
    private void ScheduleWrite()
    {
        lock (_gate)
        {
            if (_writeScheduled || _readOnly) return;
            _writeScheduled = true;
            PendingWrite = Task.Run(async () =>
            {
                try
                {
                    if (_writeDelay > TimeSpan.Zero) await Task.Delay(_writeDelay, _time).ConfigureAwait(false);
                    WriteIfDirty();
                }
                catch (Exception ex)
                {
                    Diagnostics.Error("statistics", ex);
                }
            });
        }
    }

    /// <summary>Writes what isn't written yet. False when something is left that could not be written.</summary>
    private bool WriteIfDirty()
    {
        lock (_fileGate)
        {
            string json;
            lock (_gate)
            {
                _writeScheduled = false;
                if (!_dirty) return true;
                if (!_loaded || _readOnly) return false;
                json = JsonSerializer.Serialize(_data, Options);
                _dirty = false;
            }

            try
            {
                WriteAtomic(json);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_gate) _dirty = true; // try again with the next record or on exit
                Diagnostics.Log("statistics", $"not written ({ex.GetType().Name})");
                return false;
            }
        }
    }

    private void WriteAtomic(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, json, Utf8);
        if (File.Exists(FilePath)) File.Replace(temp, FilePath, null, ignoreMetadataErrors: true);
        else File.Move(temp, FilePath);
    }
}
