using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

public sealed class CliProcessTests : IDisposable
{
    private static readonly string Ending = OperatingSystem.IsWindows() ? ".exe" : "";
    private readonly TempFolder _temp = new("cli-");
    private readonly string _name = "cfp-" + Guid.NewGuid().ToString("N"); // surely not on PATH

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task An_already_cancelled_call_never_attempts_to_start_the_program()
    {
        var cli = new ResolvedCli(_temp.At("missing"), false);
        var result = await CliProcess.RunAsync(cli, [], null, null, TimeSpan.FromSeconds(1), new CancellationToken(true));
        Assert.Equal(CliOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task The_deadline_includes_output_pipes_held_open_after_exit()
    {
        // The immediate shell exits while its short-lived background command retains stdout.
        bool windows = OperatingSystem.IsWindows();
        var cli = new ResolvedCli(windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", false);
        string[] args = windows
            ? ["/d", "/c", "start /b ping.exe -n 3 127.0.0.1"]
            : ["-c", "sleep 2 &"];
        var result = await CliProcess.RunAsync(cli, args, null, null, TimeSpan.FromMilliseconds(500), CancellationToken.None);
        Assert.Equal(CliOutcome.TimedOut, result.Outcome);
    }

    [Fact]
    public void A_program_is_found_by_its_name_alone()
    {
        var program = _temp.File($"bin/{_name}{Ending}", "");

        var found = CliProcess.Find(_name, configuredPath: null, [_temp.Path, _temp.At("bin")]);

        Assert.Equal(new ResolvedCli(program, IsShellShim: false), found);
        Assert.Null(CliProcess.Find(_name, configuredPath: null, [_temp.Path]));
    }

    [Fact]
    public void A_configured_path_is_used_as_it_is_and_never_replaced_by_a_search()
    {
        var program = _temp.File($"own/{_name}{Ending}", "");

        Assert.Equal(program, CliProcess.Find("claude", $"\"{program}\"", [])?.Path);
        Assert.Null(CliProcess.Find(_name, _temp.At("missing/claude"), [_temp.At("own")]));
    }
}
