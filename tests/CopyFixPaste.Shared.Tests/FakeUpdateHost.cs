using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

internal sealed class FakeUpdateHost : IUpdateHost
{
    // Read by the install loop on another thread while the test changes them.
    private volatile bool _isBusy;
    private volatile bool _settingsOpen;

    public bool IsBusy { get => _isBusy; set => _isBusy = value; }
    public bool SettingsOpen { get => _settingsOpen; set => _settingsOpen = value; }
    /// <summary>Every question asked: the release, whether the user started the check, and why it can't be installed.</summary>
    public List<(ReleaseInfo Release, bool Manual, string? CannotInstall)> Asked { get; } = [];
    /// <summary>The answer every question gets at once; null leaves it open until <see cref="Answer"/>.</summary>
    public UpdateChoice? AnswerAtOnce { get; set; }
    /// <summary>Questions closed because their answer no longer mattered.</summary>
    public int Withdrawn { get; private set; }
    private TaskCompletionSource<UpdateChoice>? _open;
    public List<(string Exe, IReadOnlyList<string> Arguments)> Started { get; } = [];
    public bool FailToStart { get; set; }
    public int Exits { get; private set; }

    public Task<UpdateChoice> AskAsync(ReleaseInfo release, bool manual, string? cannotInstall, CancellationToken ct)
    {
        Asked.Add((release, manual, cannotInstall));
        var answer = new TaskCompletionSource<UpdateChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() =>
        {
            if (answer.TrySetResult(UpdateChoice.Later)) Withdrawn++;
        });
        if (AnswerAtOnce is { } choice) answer.TrySetResult(choice);
        _open = answer;
        return answer.Task;
    }

    /// <summary>Answers the open question, as a click in it would.</summary>
    public void Answer(UpdateChoice choice) => _open!.TrySetResult(choice);

    public void StartProcess(string exePath, IReadOnlyList<string> arguments)
    {
        if (FailToStart) throw new System.ComponentModel.Win32Exception(2);
        Started.Add((exePath, arguments));
    }

    public void ExitApp() => Exits++;
}
