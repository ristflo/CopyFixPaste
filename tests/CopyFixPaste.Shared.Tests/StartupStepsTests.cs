using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

/// <summary>Start-up's optional steps: a failing one is logged and the next one still runs.</summary>
[Collection(DiagnosticsLogTests.Name)]
public sealed class StartupStepsTests : IDisposable
{
    private readonly string _previous = Diagnostics.LogDirectory!;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "startup-" + Guid.NewGuid().ToString("N"));

    public StartupStepsTests() => Diagnostics.Initialize(_dir);

    public void Dispose()
    {
        Diagnostics.Initialize(_previous);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void A_throwing_step_is_logged_and_the_next_one_still_runs()
    {
        var ran = new List<string>();

        bool first = StartupSteps.Run("legacy-key", () => throw new EntryPointNotFoundException("TaskDialogIndirect"));
        bool second = StartupSteps.Run("balloon", () => ran.Add("balloon"));

        Assert.False(first);
        Assert.True(second);
        Assert.Equal(["balloon"], ran);
        var log = DiagnosticsLogTests.Read();
        Assert.Contains("[startup-legacy-key] error System.EntryPointNotFoundException", log);
        Assert.DoesNotContain("TaskDialogIndirect", log); // messages stay out of the log
    }

    [Fact]
    public void A_throwing_step_with_a_value_gives_the_fallback()
    {
        bool installing = StartupSteps.Run<bool>("install-offer", () => throw new InvalidOperationException(), () => false);
        int value = StartupSteps.Run("settings", () => 7, () => 0);

        Assert.False(installing);
        Assert.Equal(7, value);
        Assert.Contains("[startup-install-offer]", DiagnosticsLogTests.Read());
    }
}

/// <summary>The tests that point the process-wide log somewhere else; they run one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class DiagnosticsLogTests
{
    public const string Name = "Diagnostics";

    /// <summary>The whole log. Other test classes run at the same time and may be writing to it.</summary>
    internal static string Read()
    {
        using var file = new FileStream(Diagnostics.LogFile!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}
